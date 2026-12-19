using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GoBoard.Core;

namespace GoBoard.Platform.Windows;

// Applies armed logical modifiers to the next mouse click outside GoBoard,
// e.g. Ctrl+click to open a link in a new tab. Keyboard strokes stay balanced
// per key; this hook also covers live key polling just after mouse-up.
// The low-level hook is installed only while a modifier is armed or a
// modified click is still held, on its own thread so rendering cannot stall it.
internal sealed class ModifierClickHook : IDisposable
{
    private const nuint Marker = 0x474f4244; // Shared with WindowsKeyboard injections.
    private const int WmApp = 0x8000, WmInject = 0x8001, WmQuit = 0x12;
    private const int WmTimer = 0x113;
    // Provisional. A local VR build is testing immediate release now that
    // focus changes and minimization no longer clear locks on eligible clicks.
    // The polling check demonstrates the timing gap, but does not establish
    // whether Unity or Discord needs this delay or why it should be 40 ms.
    private const uint ReleaseDelayMs = 40;
    private const ushort MenuMaskKey = 0xe8; // Unassigned VK; stops a bare Alt-up activating menus.

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MouseInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int Dx;
        [FieldOffset(12)] public int Dy;
        [FieldOffset(16)] public uint MouseData;
        [FieldOffset(20)] public uint Flags;
        [FieldOffset(24)] public uint Time;
        [FieldOffset(32)] public nuint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct HookInfo { public int X, Y; public uint MouseData, Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint Hwnd; public uint Message; public nuint WParam; public nint LParam; public uint Time; public int X, Y, Private; }
    private delegate nint HookProc(int code, nint wParam, nint lParam);
    private sealed record Pending(uint UpMessage, uint UpFlags, uint XButton, ushort[] Modifiers) { public bool Failed; }

    private readonly HookProc proc;
    private readonly bool selfElevated = Elevated(Environment.ProcessId) == true;
    private volatile ClickModifiers current = ClickModifiers.None;
    private Activation activation;
    internal sealed record Activation(nint Window, uint Process, int Revision, long At)
    {
        // A click can activate a frame and then focus one of its child controls.
        // Never carry a lock to another window, layout or later modifier revision.
        internal bool Matches(InputTarget previous, InputTarget next, ClickModifiers state, long now) =>
            previous.Window != 0 && previous.Layout != 0 && previous.Layout == next.Layout &&
            Window != 0 && Window == next.Window && Process == next.Process &&
            Revision == state.Revision && state.Locked.Length != 0 && state.OneShot.Length == 0 &&
            now - At is >= 0 and <= 250;
    }

    public bool IsClickActivation(InputTarget previous, InputTarget next, ClickModifiers state) =>
        Volatile.Read(ref activation)?.Matches(previous, next, state, Environment.TickCount64) == true;
    private string error;
    private int consumedSignal = -1;
    private Thread thread;
    private volatile uint threadId;
    private nint hook;
    private Pending pending; // Hook thread only.
    private ushort[] releasing = [];
    private nuint releaseTimer;
    private readonly Queue<Action> work = new(); // Hook thread only.
    private int appliedRevision = -1; // Hook thread only.
    private bool disposed;
    private volatile bool installed;
    internal bool Installed => installed; // For native checks.

    public ModifierClickHook() => proc = Callback;

    // Call on the owner thread after each state change or frame.
    public void Publish(ClickModifiers modifiers)
    {
        if (disposed || ReferenceEquals(current, modifiers)) return;
        current = modifiers;
        if (thread == null)
        {
            if (!modifiers.Any) return;
            using var ready = new ManualResetEventSlim();
            thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "GoBoard modifier clicks" };
            thread.Start();
            ready.Wait();
        }
        PostThreadMessage(threadId, WmApp, 0, 0);
    }

    // The modifier revision a click consumed, for KeyboardState.ConsumeClickModifiers.
    public int? TakeConsumed() => Interlocked.Exchange(ref consumedSignal, -1) is var revision and >= 0 ? revision : null;
    public string TakeError() => Interlocked.Exchange(ref error, null);

    private void Run(ManualResetEventSlim ready)
    {
        PeekMessage(out _, 0, 0, 0, 0); // Create the queue before accepting posts.
        threadId = GetCurrentThreadId();
        try
        {
            // The first Publish must not report readiness before WH_MOUSE_LL
            // is actually installed. Later modifier changes use the live hook.
            try { WarmUp(); Refresh(); }
            finally { ready.Set(); }
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                if (msg.Message == WmInject) Drain();
                if (msg.Message == WmApp) Refresh();
                if (msg.Message == WmTimer && msg.WParam == releaseTimer)
                {
                    FinishRelease();
                    Refresh();
                }
            }
        }
        finally
        {
            Drain();
            FinishRelease();
            if (pending is { Failed: false }) Release(pending.Modifiers); // The button-up still arrives physically.
            pending = null;
            if (hook != 0) { UnhookWindowsHookEx(hook); hook = 0; }
            installed = false;
        }
    }

    // Compile and bind the callback before installing the hook: Windows skips a
    // hook that exceeds its timeout and delivers the original event anyway.
    private void WarmUp()
    {
        RuntimeHelpers.PrepareMethod(typeof(ModifierClickHook).GetMethod(nameof(Callback), BindingFlags.NonPublic | BindingFlags.Instance)!.MethodHandle);
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<HookInfo>());
        try { Marshal.StructureToPtr(new HookInfo(), info, false); Callback(0, 0x200, info); } // WM_MOUSEMOVE passes through.
        finally { Marshal.FreeHGlobal(info); }
        _ = new ClickModifiers(0, [0x1d], [0x38], true).Chord(true).Where(scan => (GetAsyncKeyState(PhysicalKey(scan)) & 0x8000) == 0).ToArray();
        GetCursorPos(out var cursor);
        _ = AcceptsInjection(cursor.X, cursor.Y, out _, out _);
    }

    private void Refresh()
    {
        var wanted = current.Any || pending != null || releasing.Length != 0 || work.Count != 0;
        if (wanted && hook == 0)
        {
            hook = SetWindowsHookEx(14, proc, GetModuleHandle(null), 0); // WH_MOUSE_LL
            if (hook == 0) error = $"Modifier clicks unavailable ({Marshal.GetLastWin32Error()}).";
        }
        else if (!wanted && hook != 0) { UnhookWindowsHookEx(hook); hook = 0; }
        installed = hook != 0;
    }

    // SendInput inside the callback would wait on the input thread, which is
    // itself waiting on this callback. Swallow events here and inject replacements
    // from the message loop, in arrival order, right after the callback returns.
    private void Enqueue(Action action)
    {
        work.Enqueue(action);
        PostThreadMessage(threadId, WmInject, 0, 0);
    }
    private void Drain()
    {
        while (work.TryDequeue(out var action)) action();
        Refresh();
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code < 0) return CallNextHookEx(0, code, wParam, lParam);
        var info = Marshal.PtrToStructure<HookInfo>(lParam);
        var message = (uint)wParam;
        if (info.ExtraInfo == Marker) return CallNextHookEx(0, code, wParam, lParam);
        var xButton = info.MouseData >> 16;
        if (pending != null)
        {
            if (message != pending.UpMessage || message == 0x20c && xButton != pending.XButton)
                return CallNextHookEx(0, code, wParam, lParam);
            // Replace the up too, keeping the modifiers held through it:
            // apps such as browsers act on the button-up.
            var click = pending;
            pending = null;
            Enqueue(() =>
            {
                if (click.Failed) return;
                var up = new MouseInput { Type = 0, Flags = click.UpFlags, MouseData = click.XButton, ExtraInfo = Marker };
                var input = Unsafe.As<MouseInput, WindowsKeyboard.Input>(ref up);
                if (SendInput(1, [input], Marshal.SizeOf<WindowsKeyboard.Input>()) != 1)
                {
                    error = $"Windows blocked the mouse release ({Marshal.GetLastWin32Error()}).";
                    Release(click.Modifiers);
                    return;
                }
                // Some applications sample GetAsyncKeyState when processing
                // the click, after Windows has dispatched the mouse message.
                // Keep pumping hook events while giving them a frame to poll.
                if (click.Modifiers.Length == 0) return;
                releasing = click.Modifiers;
                releaseTimer = SetTimer(0, 0, ReleaseDelayMs, 0);
                if (releaseTimer == 0) FinishRelease();
            });
            return 1;
        }
        if (Button(message) is not { } button) return CallNextHookEx(0, code, wParam, lParam);
        var state = current;
        var includeOneShot = state.Revision != appliedRevision;
        var chord = state.Chord(includeOneShot)
            .Where(scan => releasing.Contains(scan) || (GetAsyncKeyState(PhysicalKey(scan)) & 0x8000) == 0).ToArray();
        // Even a plain follow-up click must be ordered after our key-ups.
        Volatile.Write(ref activation, null);
        if ((chord.Length == 0 && releasing.Length == 0) || !AcceptsInjection(info.X, info.Y, out var window, out var process))
            return CallNextHookEx(0, code, wParam, lParam);

        var data = message == 0x20b ? xButton : 0;
        var pressed = pending = new(button.UpMessage, button.UpFlags, data, chord);
        if (chord.Length != 0 && includeOneShot && state.OneShot.Length != 0)
        {
            appliedRevision = state.Revision;
            Volatile.Write(ref consumedSignal, state.Revision);
        }
        Enqueue(() =>
        {
            FinishRelease();
            // Modifiers-down and the same button-down in one ordered batch.
            var inputs = chord.Select(scan => WindowsKeyboard.MakeInput(scan, up: false)).ToList();
            var mouse = new MouseInput { Type = 0, Flags = button.Down, MouseData = data, ExtraInfo = Marker };
            inputs.Add(Unsafe.As<MouseInput, WindowsKeyboard.Input>(ref mouse));
            var array = inputs.ToArray();
            // Publish before SendInput: focus may change before it returns.
            if (state.Locked.Length != 0 && chord.Length != 0)
                Volatile.Write(ref activation, new Activation(window, process, state.Revision, Environment.TickCount64));
            var sent = SendInput((uint)array.Length, array, Marshal.SizeOf<WindowsKeyboard.Input>());
            if (sent == array.Length) return;
            var failure = Marshal.GetLastWin32Error();
            Volatile.Write(ref activation, null);
            pressed.Failed = true;
            if (ReferenceEquals(pending, pressed)) pending = null;
            Release(chord.Take((int)Math.Min(sent, (uint)chord.Length)).ToArray());
            error = $"Windows blocked the modifier click ({failure}). Try a non-admin app.";
        });
        return 1; // Swallow the original button-down.
    }

    private void FinishRelease()
    {
        if (releaseTimer != 0) KillTimer(0, releaseTimer);
        releaseTimer = 0;
        if (releasing.Length == 0) return;
        Release(releasing);
        releasing = [];
    }

    private void Release(ushort[] modifiers)
    {
        var inputs = new List<WindowsKeyboard.Input>();
        if (modifiers.Any(scan => scan is 0x38 or 0xe038))
        {
            inputs.Add(new() { Type = 1, VirtualKey = MenuMaskKey, ExtraInfo = Marker });
            inputs.Add(new() { Type = 1, VirtualKey = MenuMaskKey, Flags = 2, ExtraInfo = Marker });
        }
        inputs.AddRange(modifiers.Reverse().Select(scan => WindowsKeyboard.MakeInput(scan, up: true)));
        if (inputs.Count == 0) return;
        var array = inputs.ToArray();
        var sent = SendInput((uint)array.Length, array, Marshal.SizeOf<WindowsKeyboard.Input>());
        if (sent == array.Length) return;
        error = $"Windows blocked a modifier release ({Marshal.GetLastWin32Error()}).";
        // Retry only outstanding ups, including a partially sent Alt mask.
        var remaining = array.Skip((int)sent).Where(input => (input.Flags & 2) != 0).ToArray();
        if (SendInput((uint)remaining.Length, remaining, Marshal.SizeOf<WindowsKeyboard.Input>()) != remaining.Length)
            error = $"Windows blocked modifier cleanup ({Marshal.GetLastWin32Error()}).";
    }

    private static (uint Down, uint UpMessage, uint UpFlags)? Button(uint message) => message switch
    {
        0x201 => (0x0002u, 0x202u, 0x0004u), // Left
        0x204 => (0x0008u, 0x205u, 0x0010u), // Right
        0x207 => (0x0020u, 0x208u, 0x0040u), // Middle
        0x20b => (0x0080u, 0x20cu, 0x0100u), // X1/X2
        _ => null,
    };

    private static int PhysicalKey(ushort scan) => scan switch
    { 0x1d => 0xa2, 0x38 => 0xa4, 0xe038 => 0xa5, _ => 0xa0 };

    // GoBoard's own windows handle their own clicks. Elevated targets would
    // drop the reinjected click under UIPI, so leave those clicks untouched.
    private bool AcceptsInjection(int x, int y, out nint window, out uint process)
    {
        window = GetAncestor(WindowFromPoint(new() { X = x, Y = y }), 2);
        process = 0;
        if (window == 0) return false;
        GetWindowThreadProcessId(window, out process);
        if (process == 0 || process == Environment.ProcessId) return false;
        return selfElevated || Elevated((int)process) == false;
    }

    private static bool? Elevated(int processId)
    {
        var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == 0) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return null; // TOKEN_QUERY
            try { return GetTokenInformation(token, 20, out var elevated, 4, out _) ? elevated != 0 : null; } // TokenElevation
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        current = ClickModifiers.None;
        if (thread == null) return;
        PostThreadMessage(threadId, WmQuit, 0, 0);
        thread.Join(2000);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, int message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint milliseconds, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, WindowsKeyboard.Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string name);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(nint token, int type, out int value, int length, out int returned);
}
