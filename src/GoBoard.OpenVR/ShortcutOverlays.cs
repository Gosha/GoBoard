using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using GoBoard.Core;
using GoBoard.Platform.Windows;
using GoBoard.Presentation.Skia;
using Valve.VR;

namespace GoBoard.Vr;

// Separate launcher, palette and grab overlays. A moved palette keeps its own
// keyboard-relative pose.
internal sealed class ShortcutOverlays : IDisposable
{
    private readonly CVRSystem system;
    private readonly CVROverlay overlay;
    private readonly OverlayGraphics graphics;
    private readonly ulong main;
    private ulong button, panel, grip;
    private readonly KeyboardOverlay keyboard;
    private readonly GrabHandle grab;
    private readonly ShortcutLauncherState toggle = new();
    private readonly OverlayPointers pointers = new();
    private readonly TrackedDevicePose_t[] devices = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
    private readonly ulong left, right;
    private BoardSettings settings;
    private bool visible, panelVisible, placed, wasGrabbed;
    private int drawnToggle = -1;
    private readonly ScaledRelativePose panelPlacement = new();
    // Null until the palette is moved or restored, so the default keeps following the grid size.
    public VrKeyboardPosition SavedPosition { get; private set; }
    private float scale = 1;
    private readonly Dictionary<ulong, (uint Device, ETrackingUniverseOrigin Origin, Matrix4x4 Pose)> transforms = new();
    private readonly Dictionary<ulong, float> widths = new();
    public uint? GrabOwner => grab?.ActiveGrab != null ? grab.Controller : null;
    public bool Engaged => visible && (toggle.Hovered || toggle.CapturedDevice.HasValue ||
        panelVisible && (keyboard.Engaged || grab.Hovered || GrabOwner.HasValue));
    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    private float PanelWidth => keyboard.State.Width * ProgrammableKeys.MetersPerUnit * scale;
    private float PanelHeight => keyboard.State.Height * ProgrammableKeys.MetersPerUnit * scale;
    private Matrix4x4 GripOffset => OverlayGeometry.GrabFromPanelHeight(PanelHeight);
    // Store/grab the compact panel's pose. A message grows downward in its
    // local plane without moving the buttons, including while controller-held.
    internal static Matrix4x4 MessageOffset(KeyboardState state, float scale) => Matrix4x4.CreateTranslation(0,
        -(state.Height - ProgrammableKeys.Height(state.Shortcuts, footer: false)) * ProgrammableKeys.MetersPerUnit * scale / 2, 0);

    public ShortcutOverlays(CVRSystem system, CVROverlay overlay, OverlayGraphics graphics, ulong main, WindowsKeyboard output)
    {
        this.system = system; this.overlay = overlay; this.graphics = graphics; this.main = main;
        left = SourcePath("/user/hand/left"); right = SourcePath("/user/hand/right");
        try
        {
            Create("goboard.app.shortcuts.button", "GoBoard shortcuts button", 44, 44, .05f, ref button);
            var defaults = new ProgrammableKeySettings();
            Create("goboard.app.shortcuts", "GoBoard shortcuts", ProgrammableKeys.Width(defaults), ProgrammableKeys.Height(defaults), .2f, ref panel);
            Create("goboard.app.shortcuts.grab", "GoBoard shortcuts grab", OverlayGeometry.ShortcutGrabWidth,
                GrabHandle.LayoutHeight, OverlayGeometry.ShortcutGrabWidthInMeters, ref grip);
            keyboard = new(system, overlay, panel, graphics, shortcutsOnly: true, sharedOutput: output);
            grab = new(system, overlay, grip, graphics, OverlayGeometry.ShortcutGrabWidth);
            grab.Update(false, default);
        }
        catch { Dispose(); throw; }
    }
    private void Create(string key, string name, int width, int height, float meters, ref ulong handle)
    {
        Check(overlay.CreateOverlay(key, name, ref handle), "Create shortcut overlay");
        Check(overlay.SetOverlayWidthInMeters(handle, meters), "Set shortcut width");
        Check(overlay.SetOverlayFlag(handle, VROverlayFlags.VisibleInDashboard, true), "Show shortcut in dashboard");
        Check(overlay.SetOverlayFlag(handle, VROverlayFlags.NoBackside, false), "Shortcut backside");
        Check(overlay.SetOverlayFlag(handle, VROverlayFlags.MultiCursor, true), "Shortcut pointers");
        var mouse = new HmdVector2_t { v0 = width, v1 = height };
        Check(overlay.SetOverlayMouseScale(handle, ref mouse), "Shortcut coordinates");
        Check(overlay.SetOverlayInputMethod(handle, VROverlayInputMethod.Mouse), "Shortcut input");
    }
    public void ApplySettings(BoardSettings next)
    {
        if (settings == next) return;
        var first = settings == null;
        var reset = first || settings.PositionResetId != next.PositionResetId;
        if (settings == null || settings.ProgrammableKeys != next.ProgrammableKeys || settings.SizePercent != next.SizePercent || settings.NumpadEnabled != next.NumpadEnabled || reset)
        { grab.Update(false, default); toggle.Reset(Now, collapse: !next.ProgrammableKeys.Enabled); }
        settings = next; scale = next.Scale;
        grab.ApplySettings(next);
        keyboard.ApplySettings(next, resized: true);
        if (reset) { placed = false; SavedPosition = null; }
        if (first && next.RememberPosition && next.VrShortcutPosition is { } saved)
        {
            panelPlacement.SetLocal(saved.ToMatrix(), 1);
            SavedPosition = saved; placed = true;
        }
        drawnToggle = -1;
    }
    public void Update(bool show, float currentScale, uint? mainGrab, bool resizing)
    {
        if (settings == null) return;
        scale = currentScale;
        show &= settings.ProgrammableKeys.Enabled;
        if (visible != show) { toggle.Reset(Now); visible = show; SetVisible(button, show); }
        if (!show)
        {
            ProcessButton(false); grab.Update(false, default);
            if (panelVisible) { SetVisible(panel, false); SetVisible(grip, false); panelVisible = false; }
            keyboard.BeginFrame(false);
            var hiddenEvent = new VREvent_t();
            while (overlay.PollNextOverlayEvent(panel, ref hiddenEvent, (uint)Marshal.SizeOf<VREvent_t>())) { }
            return;
        }
        var buttonSize = ProgrammableKeys.ToggleSize * ProgrammableKeys.MetersPerUnit * scale;
        var mainWidth = OverlayGeometry.PanelWidthInMeters * scale;
        var mainHeight = OverlayGeometry.PanelHeightInMeters * scale;
        var buttonOffset = Matrix4x4.CreateTranslation(-(mainWidth + buttonSize) / 2 - .012f * scale,
            (mainHeight - buttonSize) / 2, .002f * scale);
        SetWidth(button, buttonSize);
        Relative(button, main, buttonOffset);
        SetWidth(panel, PanelWidth);
        if (!placed)
        {
            panelPlacement.SetLocal(Matrix4x4.CreateTranslation(buttonOffset.M41 - buttonSize / 2 - PanelWidth / 2 - .012f * scale,
                mainHeight / 2 - ProgrammableKeys.Height(keyboard.State.Shortcuts, footer: false) * ProgrammableKeys.MetersPerUnit * scale / 2, .002f * scale), scale);
            placed = true;
        }
        var panelOffset = panelPlacement.AtScale(scale);
        ProcessButton(show && !resizing && !mainGrab.HasValue && GrabOwner == null);
        var expanded = show && toggle.Expanded;
        if (panelVisible != expanded)
        {
            panelVisible = expanded;
            SetVisible(panel, expanded); SetVisible(grip, expanded);
            if (!expanded) grab.Update(false, default);
        }
        var raw = new HmdMatrix34_t();
        var world = Matrix4x4.Identity;
        var poseValid = expanded && overlay.GetTransformForOverlayCoordinates(main, ETrackingUniverseOrigin.TrackingUniverseStanding,
            new HmdVector2_t { v0 = KeyboardOverlay.MainTextureInfo.Width / 2f, v1 = KeyboardOverlay.MainTextureInfo.Height / 2f }, ref raw) == EVROverlayError.None &&
            OpenVrPose.TryRigid(raw, out world);
        world = OverlayGeometry.PanelFromTexture(scale) * world;
        var moved = grab.Update(poseValid, panelOffset * world, interactive: !resizing && !mainGrab.HasValue);
        if (moved.HasValue && Matrix4x4.Invert(world, out var inverse))
        {
            panelOffset = moved.Value * inverse;
            panelPlacement.SetLocal(panelOffset, scale);
            SavedPosition = VrKeyboardPosition.FromMatrix(panelPlacement.AtScale(1));
        }
        keyboard.BeginFrame(expanded && poseValid, GrabOwner ?? mainGrab, resizing);
        var e = new VREvent_t();
        while (overlay.PollNextOverlayEvent(panel, ref e, (uint)Marshal.SizeOf<VREvent_t>()))
        {
            if ((EVREventType)e.eventType == EVREventType.VREvent_ImageFailed) throw new InvalidOperationException("Shortcut palette texture failed.");
            keyboard.Process(e);
        }
        keyboard.EndFrame();
        var messageOffset = MessageOffset(keyboard.State, scale);
        if (grab.ActiveGrab is { } capture)
        {
            var pose = OpenVrPose.ToOpenVr(messageOffset * capture.ControllerOffset);
            Check(overlay.SetOverlayTransformTrackedDeviceRelative(panel, grab.Controller, ref pose), "Attach shortcut palette");
            pose = OpenVrPose.ToOpenVr(GripOffset * messageOffset * capture.ControllerOffset);
            Check(overlay.SetOverlayTransformTrackedDeviceRelative(grip, grab.Controller, ref pose), "Attach shortcut grip");
            transforms.Remove(panel); transforms.Remove(grip);
            wasGrabbed = true;
        }
        else
        {
            Relative(panel, main, messageOffset * panelOffset);
            Relative(grip, panel, GripOffset);
            if (wasGrabbed) { toggle.Reset(Now); wasGrabbed = false; }
        }
        if (drawnToggle != toggle.Revision && show)
        {
            using var bitmap = ShortcutLauncherRenderer.Render(toggle.Expanded, toggle.Hovered, settings.Theme);
            graphics.Upload(overlay, button, bitmap); drawnToggle = toggle.Revision;
        }
    }
    private void ProcessButton(bool interactive)
    {
        if (!interactive) toggle.Reset(Now);
        if (interactive) system.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, devices);
        toggle.RemoveUntracked(device => device < devices.Length && devices[device].bDeviceIsConnected && devices[device].bPoseIsValid, Now);
        var e = new VREvent_t();
        while (overlay.PollNextOverlayEvent(button, ref e, (uint)Marshal.SizeOf<VREvent_t>()))
        {
            var type = (EVREventType)e.eventType;
            if (type == EVREventType.VREvent_ImageFailed) throw new InvalidOperationException("Shortcut button texture failed.");
            if (!interactive) continue;
            var focus = type is EVREventType.VREvent_FocusEnter or EVREventType.VREvent_FocusLeave;
            if (!focus && type is not (EVREventType.VREvent_MouseMove or EVREventType.VREvent_MouseButtonDown or EVREventType.VREvent_MouseButtonUp)) continue;
            uint? device = e.trackedDeviceIndex < devices.Length && system.GetTrackedDeviceClass(e.trackedDeviceIndex) == ETrackedDeviceClass.Controller ? e.trackedDeviceIndex : null;
            if (focus && !device.HasValue)
            {
                var role = e.data.overlay.devicePath == left && left != 0 ? ETrackedControllerRole.LeftHand : e.data.overlay.devicePath == right && right != 0 ? ETrackedControllerRole.RightHand : ETrackedControllerRole.Invalid;
                if (role != ETrackedControllerRole.Invalid)
                {
                    var id = system.GetTrackedDeviceIndexForControllerRole(role);
                    if (id < devices.Length) device = id;
                }
            }
            var pointer = pointers.Resolve(focus ? e.data.overlay.cursorIndex : e.data.mouse.cursorIndex, device, type == EVREventType.VREvent_FocusEnter);
            if (!pointer.HasValue || type == EVREventType.VREvent_FocusEnter) continue;
            if (pointer.Value >= devices.Length || !devices[pointer.Value].bDeviceIsConnected || !devices[pointer.Value].bPoseIsValid) continue;
            var down = type == EVREventType.VREvent_MouseButtonDown; var up = type == EVREventType.VREvent_MouseButtonUp;
            if ((down || up) && e.data.mouse.button != (uint)EVRMouseButton.Left) continue;
            var now = Now;
            toggle.Process(pointer.Value, pointer.Value, e.data.mouse.x, e.data.mouse.y, now - e.eventAgeSeconds, now, down, up,
                type == EVREventType.VREvent_FocusLeave);
        }
    }
    private void Relative(ulong child, ulong parent, Matrix4x4 offset)
    {
        var type = VROverlayTransformType.VROverlayTransform_Absolute;
        Check(overlay.GetOverlayTransformType(parent, ref type), "Read shortcut parent transform");
        var raw = new HmdMatrix34_t();
        var origin = ETrackingUniverseOrigin.TrackingUniverseStanding;
        var device = OpenVR.k_unTrackedDeviceIndexInvalid;
        if (type == VROverlayTransformType.VROverlayTransform_TrackedDeviceRelative)
            Check(overlay.GetOverlayTransformTrackedDeviceRelative(parent, ref device, ref raw), "Read shortcut parent controller");
        else Check(overlay.GetOverlayTransformAbsolute(parent, ref origin, ref raw), "Read shortcut parent pose");
        if (!OpenVrPose.TryRigid(raw, out var parentPose)) throw new InvalidOperationException("Invalid shortcut parent pose.");
        if (parent == main) parentPose = OverlayGeometry.PanelFromTexture(scale) * parentPose;
        var transform = (device, origin, offset * parentPose);
        if (transforms.TryGetValue(child, out var previous) && previous == transform) return;
        var pose = OpenVrPose.ToOpenVr(transform.Item3);
        Check(device == OpenVR.k_unTrackedDeviceIndexInvalid ? overlay.SetOverlayTransformAbsolute(child, origin, ref pose) :
            overlay.SetOverlayTransformTrackedDeviceRelative(child, device, ref pose), "Place floating shortcut overlay");
        transforms[child] = transform;
    }
    private void SetWidth(ulong handle, float width)
    {
        if (widths.GetValueOrDefault(handle) == width) return;
        Check(overlay.SetOverlayWidthInMeters(handle, width), "Scale shortcuts"); widths[handle] = width;
    }
    private void SetVisible(ulong handle, bool value) => Check(value ? overlay.ShowOverlay(handle) : overlay.HideOverlay(handle), "Shortcut visibility");
    private static ulong SourcePath(string name) { ulong path = 0; return OpenVR.Input.GetInputSourceHandle(name, ref path) == EVRInputError.None ? path : 0; }
    private static void Check(EVROverlayError result, string operation) { if (result != EVROverlayError.None) throw new InvalidOperationException($"{operation}: {result}"); }
    public void Dispose()
    {
        keyboard?.Dispose();
        foreach (var handle in new[] { grip, panel, button }) if (handle != 0 && handle != OpenVR.k_ulOverlayHandleInvalid) overlay.DestroyOverlay(handle);
        grip = panel = button = 0;
    }
}
