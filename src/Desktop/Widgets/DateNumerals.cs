using System.Windows.Media;

namespace WindowsCalendar.Desktop.Widgets;

// Original round-ended strokes remain available without a local numeral font.
internal static class DateNumerals
{
    private static readonly string[] Strokes =
    [
        "M 26,5 C -2,5 -2,69 26,69 C 54,69 54,5 26,5 Z",
        "M 5,18 L 22,5 L 22,69",
        "M 6,22 C 8,-2 46,-1 46,22 C 46,34 30,44 6,68 L 48,68",
        "M 6,18 C 10,0 45,0 45,20 Q 45,35 24,36 C 55,34 56,69 25,69 Q 9,69 5,55",
        "M 38,69 L 38,6 L 32,6 L 5,48 L 49,48",
        "M 45,6 L 10,6 L 8,35 C 21,23 48,25 48,48 C 48,72 14,76 6,57",
        "M 45,16 C 38,-3 5,0 5,40 C 5,79 47,75 47,48 C 47,21 6,21 6,49",
        "M 5,6 L 47,6 L 17,69",
        "M 26,35 C -2,35 4,5 26,5 C 49,5 53,35 26,35 C -3,35 -2,69 26,69 C 55,69 55,35 26,35 Z",
        "M 8,58 C 15,77 48,74 48,34 C 48,-5 6,-1 6,26 C 6,53 47,53 47,25"
    ];

    internal static Geometry Outline(char digit, GlyphTypeface? face)
    {
        if (face != null)
        {
            try
            {
                if (face.CharacterToGlyphMap.TryGetValue(digit, out var index) && index != 0)
                {
                    var glyph = face.GetGlyphOutline(index, 100, 100);
                    if (glyph.Bounds is { Width: > 0, Height: > 0 })
                        return glyph.IsFrozen ? glyph.Clone() : glyph;
                }
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or FormatException
                or InvalidOperationException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                // A selected font can become unreadable after the panel has opened.
            }
        }
        var pen = new Pen(Brushes.Black, 10.5)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        return Geometry.Parse(Strokes[digit - '0']).GetWidenedPathGeometry(pen, 0.05, ToleranceType.Absolute);
    }
}
