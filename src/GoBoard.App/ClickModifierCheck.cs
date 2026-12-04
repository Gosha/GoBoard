using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using GoBoard.Core;
using GoBoard.Platform.Windows;

namespace GoBoard.App;

// Native check for armed modifiers on mouse clicks. GoBoard deliberately leaves
// its own windows' clicks alone, so the disposable target runs in a child process.
// Real injected mouse clicks land only on that topmost target; the cursor and
// previous foreground window are restored afterwards.
internal static class ClickModifierCheck
{
    public static int Run()
    {
        ApplicationConfiguration.Initialize(); // Match the target's DPI awareness for screen coordinates.
        var originalCursor = Cursor.Position;
        var originalForeground = GetForegroundWindow();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--click-modifier-target")
        { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false })!;
        var lines = new BlockingCollection<string>();
        child.OutputDataReceived += (_, e) => { if (e.Data != null) lines.Add(e.Data); };
        child.BeginOutputReadLine();
        using var hook = new ModifierClickHook();
        try
        {
            string Next(string why)
            {
                if (!lines.TryTake(out var line, 3000)) throw new InvalidOperationException($"No target report: {why}.");
                return line;
            }
            var ready = Next("target startup").Split(' ');
            Require(ready[0] == "ready", $"Unexpected target report '{string.Join(' ', ready)}'.");
            var targetWindow = (nint)long.Parse(ready[1]);
            Require(new[] { 0x10, 0x11, 0x12 }.All(vk => (GetAsyncKeyState(vk) & 0x8000) == 0), "Release physical Shift/Ctrl/Alt before running this check.");

            void Click(bool right, string expected, string why)
            {
                // Abort rather than click anything but the disposable target.
                Require(GetWindowRect(targetWindow, out var rect), "The disposable target closed.");
                var center = new Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
                SetCursorPos(center.X, center.Y);
                var under = GetAncestor(WindowFromPoint(center), 2);
                Require(under == targetWindow, $"The disposable target {targetWindow} is not under the cursor at {center} (found {under}); no click was sent.");
                SendClick(right);
                foreach (var phase in new[] { "down", "up" })
                {
                    var report = Next(why);
                    var wanted = $"{phase} {(right ? 'R' : 'L')} {expected}";
                    Require(report == wanted, $"{why}: expected '{wanted}', target saw '{report}'.");
                }
                Thread.Sleep(50); // Let the replacement button-up and modifier releases settle.
                Require(new[] { 0x10, 0x11, 0x12, 0xe8 }.All(vk => (GetAsyncKeyState(vk) & 0x8000) == 0), $"{why}: a modifier stayed held.");
            }

            Click(false, "ctrl=0 shift=0 alt=0", "Unarmed click");
            hook.Publish(new ClickModifiers(1, [0x1d], [], false));
            var wait = Stopwatch.StartNew();
            while (!hook.Installed && wait.ElapsedMilliseconds < 3000) Thread.Sleep(10);
            Require(hook.Installed, "The mouse hook was not installed.");
            Click(false, "ctrl=1 shift=0 alt=0", "One-shot Ctrl click");
            Require(hook.TakeConsumed() == 1, "One-shot Ctrl click was not reported as consumed.");
            Click(false, "ctrl=0 shift=0 alt=0", "Second click before republishing reused a consumed one-shot");

            hook.Publish(new ClickModifiers(2, [], [0x2a], false));
            Click(true, "ctrl=0 shift=1 alt=0", "Locked Shift right click");
            Click(false, "ctrl=0 shift=1 alt=0", "Locked Shift persisted");
            Require(hook.TakeConsumed() == null, "Locked Shift was reported as consumed.");

            hook.Publish(new ClickModifiers(3, [0x38], [0x1d], false));
            Click(false, "ctrl=1 shift=0 alt=1", "Locked Ctrl with one-shot Alt");
            Require(hook.TakeConsumed() == 3, "One-shot Alt was not reported as consumed.");
            Click(false, "ctrl=1 shift=0 alt=0", "Locked Ctrl after Alt consumption");

            hook.Publish(ClickModifiers.None);
            wait.Restart();
            while (hook.Installed && wait.ElapsedMilliseconds < 3000) Thread.Sleep(10);
            Require(!hook.Installed, "The mouse hook stayed installed after disarming.");
            Click(false, "ctrl=0 shift=0 alt=0", "Disarmed click");
            Require(hook.TakeError() == null, "The hook reported an input error.");
            Console.WriteLine("Click modifier check passed: one-shot Ctrl/Alt and locked Shift/Ctrl reached a separate-process target, one-shots were consumed once, and no modifier stayed held.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"Click modifier check failed: {ex.Message}"); return 1; }
        finally
        {
            hook.Dispose();
            try { child.StandardInput.Close(); if (!child.WaitForExit(2000)) child.Kill(); } catch (Exception) { }
            SetCursorPos(originalCursor.X, originalCursor.Y);
            if (originalForeground != 0) SetForegroundWindow(originalForeground);
        }
    }

    // Child process: a disposable topmost window that reports each click and
    // the modifier state Windows attached to it. Exits when stdin closes.
    public static int RunTarget()
    {
        ApplicationConfiguration.Initialize();
        using var form = new TargetForm();
        form.Shown += (_, _) => form.BeginInvoke(() =>
        {
            form.TopMost = true;
            Console.WriteLine($"ready {(long)form.Handle}");
            Console.Out.Flush();
        });
        new Thread(() => { Console.In.ReadToEnd(); form.BeginInvoke(form.Close); }) { IsBackground = true }.Start();
        Application.Run(form);
        return 0;
    }

    private sealed class TargetForm : Form
    {
        public TargetForm()
        {
            Text = "GoBoard click modifier check";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new(320, 200);
        }
        // Without CS_DBLCLKS every press arrives as a plain button-down.
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ClassStyle &= ~0x8; return p; } }
        protected override void WndProc(ref Message m)
        {
            var report = m.Msg switch { 0x201 => "down L", 0x202 => "up L", 0x204 => "down R", 0x205 => "up R", _ => null };
            if (report != null)
            {
                var keys = (long)m.WParam;
                // MK_CONTROL/MK_SHIFT come with the message; Alt uses the queue's key state.
                Console.WriteLine($"{report} ctrl={((keys & 8) != 0 ? 1 : 0)} shift={((keys & 4) != 0 ? 1 : 0)} alt={((GetKeyState(0x12) & 0x8000) != 0 ? 1 : 0)}");
                Console.Out.Flush();
            }
            base.WndProc(ref m);
        }
    }

    private static void SendClick(bool right)
    {
        var inputs = new MouseInput[]
        {
            new() { Type = 0, Flags = right ? 0x0008u : 0x0002u },
            new() { Type = 0, Flags = right ? 0x0010u : 0x0004u },
        };
        foreach (var input in inputs)
        {
            Require(SendInput(1, [input], Marshal.SizeOf<MouseInput>()) == 1, "Windows blocked the test click.");
            Thread.Sleep(30);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MouseInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(20)] public uint Flags;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, MouseInput[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
}
