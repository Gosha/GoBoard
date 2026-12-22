using System.Numerics;
using GoBoard.Core;
using Valve.VR;

namespace GoBoard.Vr;

internal sealed class ChildOverlayPlacement(ulong main, ChildOverlayPlacement.ITransforms transforms)
{
    internal readonly record struct Transform(uint Device, ETrackingUniverseOrigin Origin, Matrix4x4 Pose);
    internal interface ITransforms
    {
        Transform Read(ulong parent);
        void Write(ulong child, Transform transform);
    }

    private readonly Dictionary<ulong, Transform> lastWritten = new();

    public ChildOverlayPlacement(ulong main, CVROverlay overlay) : this(main, new NativeTransforms(overlay)) { }

    public void Place(ulong child, ulong parent, Matrix4x4 offset, float scale)
    {
        var frame = transforms.Read(parent);
        if (!RelativePose.TryRigid(frame.Pose, out var pose))
            throw new InvalidOperationException("Invalid parent overlay pose.");
        // Only the main keyboard texture includes padding. A nested grip already follows its panel.
        if (parent == main) pose = OverlayGeometry.PanelFromTexture(scale) * pose;
        var next = frame with { Pose = offset * pose };
        if (lastWritten.TryGetValue(child, out var previous) && previous == next) return;
        transforms.Write(child, next);
        lastWritten[child] = next;
    }

    public void Attach(ulong child, uint controller, Matrix4x4 offset)
    {
        // A grab overrides placement even if the released child returns to its old pose.
        lastWritten.Remove(child);
        transforms.Write(child, new(controller, ETrackingUniverseOrigin.TrackingUniverseStanding, offset));
    }

    private sealed class NativeTransforms(CVROverlay overlay) : ITransforms
    {
        public Transform Read(ulong parent)
        {
            var type = VROverlayTransformType.VROverlayTransform_Absolute;
            Check(overlay.GetOverlayTransformType(parent, ref type), "Read parent overlay transform");
            var raw = new HmdMatrix34_t();
            var origin = ETrackingUniverseOrigin.TrackingUniverseStanding;
            var device = OpenVR.k_unTrackedDeviceIndexInvalid;
            if (type == VROverlayTransformType.VROverlayTransform_TrackedDeviceRelative)
                Check(overlay.GetOverlayTransformTrackedDeviceRelative(parent, ref device, ref raw), "Read parent controller");
            else Check(overlay.GetOverlayTransformAbsolute(parent, ref origin, ref raw), "Read parent pose");
            return new(device, origin, OpenVrPose.FromOpenVr(raw));
        }

        public void Write(ulong child, Transform transform)
        {
            var pose = OpenVrPose.ToOpenVr(transform.Pose);
            Check(transform.Device == OpenVR.k_unTrackedDeviceIndexInvalid
                ? overlay.SetOverlayTransformAbsolute(child, transform.Origin, ref pose)
                : overlay.SetOverlayTransformTrackedDeviceRelative(child, transform.Device, ref pose), "Place child overlay");
        }

        private static void Check(EVROverlayError error, string operation)
        {
            if (error != EVROverlayError.None) throw new InvalidOperationException($"{operation}: {error}");
        }
    }
}
