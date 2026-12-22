using System.Numerics;
using GoBoard.Core;
using GoBoard.Vr;
using Valve.VR;
using Xunit;
using Transform = GoBoard.Vr.ChildOverlayPlacement.Transform;

namespace GoBoard.Tests;

public sealed class ChildOverlayPlacementTests
{
    private const ulong Main = 1, Panel = 2, Grip = 3;
    private static readonly Transform Absolute = new(OpenVR.k_unTrackedDeviceIndexInvalid,
        ETrackingUniverseOrigin.TrackingUniverseSeated, Matrix4x4.Identity);

    private sealed class RecordingTransforms : ChildOverlayPlacement.ITransforms
    {
        public readonly Dictionary<ulong, Transform> Poses = new() { [Main] = Absolute };
        public int Writes;
        public bool Fail;
        public Transform Read(ulong parent) => Poses[parent];
        public void Write(ulong child, Transform transform)
        {
            if (Fail) throw new InvalidOperationException();
            Poses[child] = transform;
            Writes++;
        }
    }

    [Fact]
    public void NestedGripInheritsOriginAndCorrectsMainPaddingOnlyOnce()
    {
        var io = new RecordingTransforms();
        var placement = new ChildOverlayPlacement(Main, io);
        var parent = Matrix4x4.CreateRotationX(.4f) * Matrix4x4.CreateTranslation(1, 2, 3);
        io.Poses[Main] = Absolute with { Pose = parent };
        var panel = Matrix4x4.CreateRotationZ(.3f);
        var grip = Matrix4x4.CreateTranslation(0, .1f, 0);
        placement.Place(Panel, Main, panel, 1.5f);
        placement.Place(Grip, Panel, grip, 1.5f);
        var result = io.Poses[Grip];
        Assert.Equal(Absolute.Device, result.Device);
        Assert.Equal(Absolute.Origin, result.Origin);
        Assert.True(RelativePose.Near(grip * panel * OverlayGeometry.PanelFromTexture(1.5f) * parent, result.Pose));
    }

    [Fact]
    public void UnchangedPoseStillRebindsOnControllerChangeAndRelease()
    {
        var io = new RecordingTransforms();
        var placement = new ChildOverlayPlacement(Main, io);
        void Place() => placement.Place(Panel, Main, Matrix4x4.Identity, 1);
        Place();
        Place();
        Assert.Equal(1, io.Writes);
        io.Poses[Main] = Absolute with { Device = 7 };
        Place();
        Assert.Equal(2, io.Writes);
        var expected = io.Poses[Panel];
        Assert.Equal(7u, expected.Device);
        placement.Attach(Panel, 9, Matrix4x4.Identity);
        Assert.Equal(9u, io.Poses[Panel].Device);
        Place();
        Assert.Equal(expected, io.Poses[Panel]);
        Assert.Equal(4, io.Writes);
    }

    [Fact]
    public void InvalidParentsAndFailedWritesNeverPopulateCache()
    {
        var io = new RecordingTransforms();
        var placement = new ChildOverlayPlacement(Main, io);
        void Place() => placement.Place(Panel, Main, Matrix4x4.Identity, 1);
        io.Poses[Main] = default;
        Assert.Throws<InvalidOperationException>(Place);
        Assert.Equal(0, io.Writes);
        io.Poses[Main] = Absolute;
        io.Fail = true;
        Assert.Throws<InvalidOperationException>(Place);
        io.Fail = false;
        Place();
        Assert.Equal(1, io.Writes);
    }
}
