using TubeBurn.Domain;

namespace TubeBurn.BlurayAuthoring;

internal sealed record BlurayMenuButton(
    int X, int Y, int Width, int Height, ButtonNavigation Navigation, IReadOnlyList<HdmvCommand> Commands);

/// <summary>One segment of a menu graphics stream; <paramref name="DecodedPixels"/> sets its decoding time.</summary>
internal sealed record GraphicsSegment(byte[] Data, int DecodedPixels = 0)
{
    public byte Type => Data[0];
}

/// <summary>
/// Encodes one menu page as an interactive graphics display set. The page's picture, including its
/// button labels, is the video underneath; the graphics only outline the selected button.
/// </summary>
internal static class InteractiveGraphics
{
    public const byte PaletteSegment = 0x14;
    public const byte ObjectSegment = 0x15;
    public const byte CompositionSegment = 0x18;
    public const byte EndSegment = 0x80;

    public const int FrameWidth = 1920;
    public const int FrameHeight = 1080;

    private const int NoReference = 0xFFFF;
    private const int BorderThickness = 7;
    private const byte SelectedBorder = 1;
    private const byte ActivatedBorder = 2;
    private const byte SelectedFill = 3;
    private const byte ActivatedFill = 4;
    private const int MaxSegmentPayload = 0xFFE0;

    public static List<GraphicsSegment> BuildMenu(IReadOnlyList<BlurayMenuButton> buttons, BlurayPictureFormat format)
    {
        if (buttons.Count is 0 or > 255)
            throw new ArgumentException("A menu page needs 1 to 255 buttons.", nameof(buttons));

        // Buttons of the same size share their outlines, which keeps loading fast.
        var sizes = buttons.Select(button => (button.Width, button.Height)).Distinct().ToList();
        var objects = new List<GraphicsSegment>();
        for (var i = 0; i < sizes.Count; i++)
        {
            objects.AddRange(BuildObject(i * 2, sizes[i], SelectedBorder, SelectedFill));
            objects.AddRange(BuildObject(i * 2 + 1, sizes[i], ActivatedBorder, ActivatedFill));
        }

        var groups = new ByteWriter();
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            var selectedObject = sizes.IndexOf((button.Width, button.Height)) * 2;
            WriteButton(groups, i + 1, button, autoActivate: false, selectedObject, selectedObject + 1);
        }

        return [BuildComposition(groups, buttons.Count, format), BuildPalette(), .. objects, new([EndSegment, 0, 0])];
    }

    /// <summary>
    /// A page whose only button is invisible and presses itself as soon as the page appears: at once,
    /// or if <paramref name="onPopupKey"/> is set, when the viewer presses the remote's pop-up menu key.
    /// </summary>
    public static List<GraphicsSegment> BuildAutomaticAction(
        IReadOnlyList<HdmvCommand> commands, BlurayPictureFormat format, bool onPopupKey)
    {
        var button = new BlurayMenuButton(0, 0, 8, 8, new ButtonNavigation(1, 1, 1, 1), commands);
        var groups = new ByteWriter();
        WriteButton(groups, 1, button, autoActivate: true, 0, 0);
        return [BuildComposition(groups, 1, format, onPopupKey), BuildPalette(), .. BuildObject(0, (8, 8), 0, 0), new([EndSegment, 0, 0])];
    }

    private static void WriteButton(
        ByteWriter writer, int id, BlurayMenuButton button, bool autoActivate, int selectedObject, int activatedObject)
    {
        if (button.X < 0 || button.Y < 0 || button.X + button.Width > FrameWidth || button.Y + button.Height > FrameHeight)
            throw new ArgumentException($"Menu button {id} lies outside the picture.", nameof(button));

        // One button per overlap group: only buttons that replace each other share a group.
        writer.U16(id).U8(1);
        writer.U16(id).U16(NoReference).U8(autoActivate ? 0x80 : 0);
        writer.U16(button.X).U16(button.Y);
        writer.U16(button.Navigation.Up).U16(button.Navigation.Down).U16(button.Navigation.Left).U16(button.Navigation.Right);
        writer.U16(NoReference).U16(NoReference).U8(0);                        // normal state: nothing drawn
        writer.U8(0xFF).U16(selectedObject).U16(selectedObject).U8(0);         // no sound
        writer.U8(0xFF).U16(activatedObject).U16(activatedObject);
        writer.U16(button.Commands.Count);
        foreach (var command in button.Commands)
            command.WriteTo(writer);
    }

    private static GraphicsSegment BuildComposition(
        ByteWriter buttonGroups, int buttonCount, BlurayPictureFormat format, bool onPopupKey = false)
    {
        var composition = new ByteWriter()
            .U8(onPopupKey ? 0x40 : 0)   // multiplexed with the video; pop-up or always visible
            .Zeros(5).Zeros(5).U24(0)    // no timeouts
            .U8(1);                      // one page
        composition.U8(0).U8(0).Zeros(8) // page id, version, no blocked user operations
            .U8(0).U8(0)                 // no effect when the page appears
            .U8(0).U8(0)                 // or disappears
            .U8(0)                       // no animation
            .U16(1).U16(NoReference)     // first button selected; none pressed by default
            .U8(0).U8(buttonCount)
            .Bytes(buttonGroups.ToArray());

        var payload = new ByteWriter()
            .U16(FrameWidth).U16(FrameHeight).U8(((int)format & 0x0F) << 4) // frame rate
            .U16(0).U8(0x80)                 // starts a new epoch
            .U8(0xC0)                        // complete in this segment
            .U24(composition.Length).Bytes(composition.ToArray());
        return Segment(CompositionSegment, payload);
    }

    private static GraphicsSegment BuildPalette() => Segment(PaletteSegment, new ByteWriter()
        .U8(0).U8(0)
        .U8(0).U8(16).U8(128).U8(128).U8(0)                           // transparent
        .U8(SelectedBorder).U8(156).U8(179).U8(51).U8(255)            // amber: shows on light and dark menus
        .U8(ActivatedBorder).U8(120).U8(90).U8(160).U8(255)           // light blue, as on DVDs
        .U8(SelectedFill).U8(156).U8(179).U8(51).U8(48)
        .U8(ActivatedFill).U8(120).U8(90).U8(160).U8(96));

    private static List<GraphicsSegment> BuildObject(int id, (int Width, int Height) size, byte border, byte fill)
    {
        var pixels = new ByteWriter();
        for (var y = 0; y < size.Height; y++)
        {
            if (y < BorderThickness || y >= size.Height - BorderThickness || size.Width <= 2 * BorderThickness)
            {
                WriteRun(pixels, border, size.Width);
            }
            else
            {
                WriteRun(pixels, border, BorderThickness);
                WriteRun(pixels, fill, size.Width - 2 * BorderThickness);
                WriteRun(pixels, border, BorderThickness);
            }
            pixels.U16(0); // end of line
        }

        var data = new ByteWriter().U24(pixels.Length + 4).U16(size.Width).U16(size.Height).Bytes(pixels.ToArray()).ToArray();
        var segments = new List<GraphicsSegment>();
        for (var offset = 0; offset < data.Length; offset += MaxSegmentPayload)
        {
            var part = data.AsSpan(offset, Math.Min(MaxSegmentPayload, data.Length - offset));
            var isLast = offset + part.Length == data.Length;
            var sequence = (offset == 0 ? 0x80 : 0) | (isLast ? 0x40 : 0);
            segments.Add(Segment(ObjectSegment,
                new ByteWriter().U16(id).U8(0).U8(sequence).Bytes(part),
                isLast ? size.Width * size.Height : 0));
        }
        return segments;
    }

    private static void WriteRun(ByteWriter writer, byte color, int length)
    {
        while (length > 0)
        {
            var run = Math.Min(length, 0x3FFF);
            length -= run;
            if (color != 0 && run < 3)
            {
                for (var i = 0; i < run; i++)
                    writer.U8(color);
                continue;
            }

            writer.U8(0);
            var colorFlag = color != 0 ? 0x80 : 0;
            if (run < 64)
                writer.U8(colorFlag | run);
            else
                writer.U8(colorFlag | 0x40 | (run >> 8)).U8(run & 0xFF);
            if (color != 0)
                writer.U8(color);
        }
    }

    private static GraphicsSegment Segment(byte type, ByteWriter payload, int decodedPixels = 0) =>
        new(new ByteWriter().U8(type).Sized16(payload).ToArray(), decodedPixels);
}
