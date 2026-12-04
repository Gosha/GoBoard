namespace GoBoard.Core;

// Logical Ctrl/Alt/AltGr/Shift modes applied to the next mouse click outside
// GoBoard. Win is excluded: it uses arm-then-tap behavior for shortcuts only.
internal sealed record ClickModifiers(int Revision, ushort[] OneShot, ushort[] Locked, bool AltGrUsesCtrl)
{
    public static readonly ClickModifiers None = new(0, [], [], false);
    internal static readonly ushort[] Order = [0x1d, 0x38, 0xe038, 0x2a];
    public bool Any => OneShot.Length + Locked.Length > 0;

    // One-shots apply once per revision; locked modifiers apply to every click.
    public ushort[] Chord(bool includeOneShot)
    {
        bool Active(ushort scan) => Locked.Contains(scan) || includeOneShot && OneShot.Contains(scan);
        return Order.Where(scan => Active(scan) || scan == 0x1d && AltGrUsesCtrl && Active(0xe038)).ToArray();
    }
}
