using System.Security.Cryptography;
using System.Diagnostics;
using System.Numerics;
using GoBoard.Core;
using OpenTK.Graphics.OpenGL4;
using SkiaSharp;
using Valve.VR;

namespace GoBoard.Vr;

// Explicit native check: a transparent, uniquely named overlay, no settings writes
// or input events. Kept out of the headset-independent regression test suite.
internal static class ShortcutResizeCheck
{
    public static int Run(bool numpad = false, bool verifyInactivity = false)
    {
        var error = EVRInitError.None;
        var system = OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
        if (error != EVRInitError.None) throw new InvalidOperationException($"Initialize resize check: {error}");
        OverlayGraphics graphics = null;
        KeyboardOverlay keyboard = null;
        ulong handle = 0;
        try
        {
            var overlay = OpenVR.Overlay;
            Check(overlay.CreateOverlay("goboard.check.shortcut-resize." + Guid.NewGuid().ToString("N"),
                "GoBoard transparent shortcut resize check", ref handle));
            // Intersection queries require ShowOverlay. Keep it transparent and
            // away from the play space, with no mouse input method enabled.
            Check(overlay.SetOverlayAlpha(handle, 0));
            Check(overlay.ShowOverlay(handle));
            var transform = Matrix4x4.CreateFromYawPitchRoll(.3f, -.2f, .1f) * Matrix4x4.CreateTranslation(0, -100, 0);
            var pose = OpenVrPose.ToOpenVr(transform);
            Check(overlay.SetOverlayTransformAbsolute(handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref pose));
            graphics = new();
            keyboard = new(system, overlay, handle, graphics, shortcutsOnly: !numpad, enableModifierClicks: false);
            var grids = Enumerable.Range(1, ProgrammableKeySettings.MaxColumns).Reverse()
                .SelectMany(c => Enumerable.Range(1, ProgrammableKeySettings.MaxRows).Reverse().Select(r => (Columns: c, Rows: r))).ToArray();
            // Include default settings before enablement, every size in both
            // directions, and returns to previously submitted sizes.
            var settings = new BoardSettings { SoundEnabled = false };
            (string Theme, int Columns, int Rows, int Height)? lastIdentity = null;
            string lastFingerprint = null;
            var updates = 0;
            Verify(settings);
            foreach (var theme in new[] { BoardThemes.SteamSoft, BoardThemes.SteamFlat })
                if (numpad)
                    foreach (var enabled in new[] { true, false, true, false, true, false })
                        Verify(settings with { Theme = theme, NumpadEnabled = enabled });
                else
                    foreach (var grid in grids.Concat(grids.Reverse()))
                    foreach (var message in new[] { null, "Input blocked", null })
                        Verify(settings with { Theme = theme, ProgrammableKeys = new() { Enabled = true, Columns = grid.Columns, Rows = grid.Rows } }, message);
            Console.WriteLine($"SteamVR {(numpad ? "numpad" : "shortcut")} resize check passed: {updates} updates, both themes, texture readback, physical dimensions, pointer scale, ray hitboxes and UV orientation at 50/100/150% scale. No input or user settings changed.");
            if (verifyInactivity) Console.WriteLine("SteamVR inactivity input check passed: hidden/faded surfaces disable mouse input; miniature hover enables mouse input without typing, including geometry edits; reveal restores keyboard input. Controller interaction still requires headset acceptance.");
            return 0;

            void Verify(BoardSettings next, string message = null)
            {
                keyboard.ApplySettings(next, resized: true);
                var state = keyboard.State;
                var meters = ProgrammableKeys.MetersPerUnit * (++updates % 3 + 1) / 2f;
                var expectedWidth = (numpad ? OverlayGeometry.Width(true) : state.Width) * meters;
                Check(overlay.SetOverlayWidthInMeters(handle, expectedWidth));
                keyboard.BeginFrame(true);
                if (!numpad) keyboard.ReportError(message);
                keyboard.EndFrame();
                var expectedHeight = state.Height * meters;
                if (!numpad)
                    Require(state.ShortcutFooter == !string.IsNullOrWhiteSpace(message ?? state.Layout.Notice),
                        "Message visibility did not update panel geometry");
                Require(GL.GetError() == ErrorCode.NoError, "OpenGL publication error");
                var texture = numpad ? KeyboardOverlay.MainTextureInfo : KeyboardOverlay.ShortcutTextureInfo;
                uint width = 0, height = 0;
                Check(overlay.GetOverlayTextureSize(handle, ref width, ref height));
                Require(width == texture.Width && height == texture.Height, "Texture dimensions changed");
                var mouse = new HmdVector2_t();
                Check(overlay.GetOverlayMouseScale(handle, ref mouse));
                Require(mouse.v0 == texture.Width && mouse.v1 == texture.Height, "Pointer aspect differs from raster");
                var bounds = new VRTextureBounds_t();
                Check(overlay.GetOverlayTextureBounds(handle, ref bounds));
                Require(bounds.uMin == 0 && bounds.uMax == 1 && bounds.vMin == 1 && bounds.vMax == 0, "Texture orientation changed");
                float physicalWidth = 0, texelAspect = 0;
                Check(overlay.GetOverlayWidthInMeters(handle, ref physicalWidth));
                Check(overlay.GetOverlayTexelAspect(handle, ref texelAspect));
                Require(Math.Abs(physicalWidth - expectedWidth) < .00001f &&
                    Math.Abs(physicalWidth * height / width / texelAspect - expectedHeight) < .00001f,
                    "Stale physical panel dimensions");

                bool Ray(float x, float y, out VROverlayIntersectionResults_t hit)
                {
                    var source = Vector3.Transform(new((x - (numpad ? OverlayGeometry.Width(true) : state.Width) / 2f) * meters,
                        (state.Height / 2f - y) * meters, 1), transform);
                    var direction = Vector3.TransformNormal(-Vector3.UnitZ, transform);
                    var ray = new VROverlayIntersectionParams_t
                    {
                        eOrigin = ETrackingUniverseOrigin.TrackingUniverseStanding,
                        vSource = new() { v0 = source.X, v1 = source.Y, v2 = source.Z },
                        vDirection = new() { v0 = direction.X, v1 = direction.Y, v2 = direction.Z }
                    };
                    hit = new();
                    return overlay.ComputeOverlayIntersection(handle, ref ray, ref hit);
                }
                // SteamVR's intersection cache can lag a width/pose change.
                // Wait for an off-center ray, then check every key without retries.
                var ready = Stopwatch.StartNew();
                var expectedU = numpad
                    ? (KeyboardOverlay.MainContentBounds(state).Left + state.Width * .25f * OverlayGeometry.RasterScale) / texture.Width : .25f;
                while (!Ray(state.Width * .25f, state.Height * .25f, out var center) ||
                    Math.Abs(center.vUVs.v0 - expectedU) > .0005f || Math.Abs(center.vUVs.v1 - .75f) > .0005f)
                {
                    Require(ready.Elapsed.TotalSeconds < 2, "SteamVR ray coordinates do not match the displayed grid");
                    Thread.Sleep(10);
                }
                foreach (var key in state.Keys)
                {
                    var b = key.Bounds;
                    foreach (var (x, y) in new[] { (b.X + b.Width / 2, b.Y + b.Height / 2),
                        (b.X + 1, b.Y + 1), (b.X + b.Width - 1, b.Y + b.Height - 1) })
                    {
                        Require(Ray(x, y, out var hit), $"Ray missed {key.Id}");
                        var p = numpad ? KeyboardOverlay.MainPointerPosition(hit.vUVs.v0 * mouse.v0, hit.vUVs.v1 * mouse.v1, state) :
                            KeyboardOverlay.ShortcutPointerPosition(hit.vUVs.v0 * mouse.v0, hit.vUVs.v1 * mouse.v1, state);
                        Require(Math.Abs(p.X - x) < .03f && Math.Abs(p.Y - (state.Height - y)) < .03f &&
                            state.Hit(p.X, p.Y) == key, $"Ray targets the wrong shortcut at {key.Id}");
                    }
                }
                foreach (var (x, y) in new[] { (-2f, state.Height / 2f), (state.Width + 2f, state.Height / 2f),
                    (state.Width / 2f, -2f), (state.Width / 2f, state.Height + 2f) })
                {
                    if (!Ray(x, y, out var hit)) continue;
                    // ComputeOverlayIntersection also reports the transparent
                    // raster margins; the controller intersection mask is separate.
                    Require(numpad && !state.NumpadEnabled && (x < 0 || x > state.Width), "Ray hit outside the raster");
                    var p = KeyboardOverlay.MainPointerPosition(hit.vUVs.v0 * mouse.v0, hit.vUVs.v1 * mouse.v1, state);
                    Require(state.Hit(p.X, p.Y) == null, "Transparent padding targets a key");
                }
                if (numpad)
                {
                    var margin = OverlayGeometry.Width(true) - state.Width;
                    Require(!Ray(-2, state.Height / 2f, out _) &&
                        !Ray(state.Width + margin + 2, state.Height / 2f, out _), "Ray hit outside the fixed raster");
                    Require(Math.Abs(texelAspect - 1) < .00001f, "Numpad toggle changed texel aspect");
                }
                using var pixels = new SKBitmap(texture);
                // The fixed-size panel can still read back the preceding
                // texture until the compositor has presented the new frame.
                if (numpad)
                    for (var frame = 0; frame < 2; frame++) overlay.WaitFrameSync(100);
                Check(overlay.GetOverlayImageData(handle, pixels.GetPixels(), (uint)pixels.ByteCount, ref width, ref height));
                if (numpad && !state.NumpadEnabled)
                {
                    var content = KeyboardOverlay.MainContentBounds(state);
                    for (var y = 0; y < pixels.Height; y++)
                    for (var x = (int)content.Right; x < pixels.Width; x++)
                        Require(pixels.GetPixel(x, y).Alpha == 0,
                            "Narrow keyboard left stale pixels in the raster padding");
                }
                var fingerprint = Convert.ToHexString(SHA256.HashData(pixels.Bytes));
                var identity = (next.Theme, Columns: numpad ? state.Width : next.ProgrammableKeys.Columns,
                    Rows: numpad ? state.Height : next.ProgrammableKeys.Rows, state.Height);
                if (lastIdentity.HasValue && lastIdentity != identity)
                    Require(lastFingerprint != fingerprint, $"Panel image did not update at {updates} ({lastIdentity} to {identity})");
                lastIdentity = identity; lastFingerprint = fingerprint;
                if (verifyInactivity)
                {
                    var method = VROverlayInputMethod.Mouse;
                    if (updates == 1)
                    {
                        // Change only logical state. The diagnostic has no mouse hook.
                        var ctrl = state.Keys.First(k => k.Id == "Ctrl").Bounds;
                        var time = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency + 1;
                        state.Enter(0, 7, time);
                        for (var i = 0; i < 2; i++)
                        {
                            time += .1;
                            Require(state.Press(0, 7, ctrl.X + ctrl.Width / 2, state.Height - ctrl.Y - ctrl.Height / 2, time, time),
                                "Could not arm diagnostic Ctrl");
                            state.Up(0, 7, time + .01);
                        }
                        keyboard.SuppressInput(true, revealOnHover: true);
                        string ReadMiniature(string name)
                        {
                            keyboard.EndFrame();
                            Require(!keyboard.AcceptsKeyInput, "Refreshing the miniature enabled typing");
                            for (var frame = 0; frame < 2; frame++) overlay.WaitFrameSync(100);
                            Check(overlay.GetOverlayImageData(handle, pixels.GetPixels(), (uint)pixels.ByteCount, ref width, ref height));
                            if (Environment.GetEnvironmentVariable("GOBOARD_INACTIVITY_ARTIFACTS") is { Length: > 0 } folder)
                            {
                                Directory.CreateDirectory(folder);
                                using var preview = pixels.Resize(texture.WithSize(texture.Width / 4, texture.Height / 4), new SKSamplingOptions(SKFilterMode.Linear));
                                using var png = preview.Encode(SKEncodedImageFormat.Png, 100);
                                using var file = File.Create(Path.Combine(folder, $"vr-miniature-{name}.png"));
                                png.SaveTo(file);
                            }
                            return Convert.ToHexString(SHA256.HashData(pixels.Bytes));
                        }
                        Require(ReadMiniature("locked") != fingerprint, "Miniature did not show locked Ctrl");
                        state.Cancel(time + .2);
                        Require(ReadMiniature("cleared") == fingerprint, "Miniature retained stale Ctrl after cancellation");
                    }
                    keyboard.SuppressInput(true);
                    keyboard.BeginFrame(false);
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.None, "Idle keyboard retained mouse input");
                    keyboard.ApplySettings(next with { NumpadEnabled = !next.NumpadEnabled }, resized: true);
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.None, "Geometry edit enabled idle input");
                    keyboard.SuppressInput(true, revealOnHover: true);
                    keyboard.BeginFrame(true); // Suppression must win over host activation.
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.Mouse && !keyboard.AcceptsKeyInput,
                        "Miniature must accept hover without accepting key presses");
                    keyboard.ApplySettings(next, resized: true);
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.Mouse && !keyboard.AcceptsKeyInput,
                        "Geometry edit changed miniature hover/input policy");
                    keyboard.SuppressInput(true);
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.None, "Leaving miniature hover did not restore pass-through");
                    keyboard.SuppressInput(false);
                    keyboard.BeginFrame(true);
                    Check(overlay.GetOverlayInputMethod(handle, ref method));
                    Require(method == VROverlayInputMethod.Mouse && keyboard.AcceptsKeyInput, "Reveal failed to restore keyboard input");
                    // The isolated check overlay itself must never receive input.
                    Check(overlay.SetOverlayInputMethod(handle, VROverlayInputMethod.None));
                }
                if (Environment.GetEnvironmentVariable("GOBOARD_SHORTCUT_ARTIFACTS") is { Length: > 0 } directory &&
                    (identity.Columns, identity.Rows) is (1, 1) or (4, 5))
                {
                    Directory.CreateDirectory(directory);
                    // Undo the fixed-raster stretch for a preview of the actual
                    // physical proportions reported by SteamVR above.
                    using var preview = pixels.Resize(new SKImageInfo(state.Width * 3, state.Height * 3,
                        SKColorType.Rgba8888, SKAlphaType.Unpremul), new SKSamplingOptions(SKFilterMode.Linear));
                    using var png = preview.Encode(SKEncodedImageFormat.Png, 100);
                    using var file = File.Create(Path.Combine(directory, $"vr-resize-{identity.Columns}x{identity.Rows}-{next.Theme}.png"));
                    png.SaveTo(file);
                }
            }
        }
        finally
        {
            keyboard?.Dispose();
            if (handle != 0) OpenVR.Overlay.DestroyOverlay(handle);
            OpenVR.Shutdown();
            graphics?.Dispose();
        }
    }

    private static void Check(EVROverlayError error)
    {
        if (error != EVROverlayError.None) throw new InvalidOperationException($"Shortcut resize check: {error}");
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
