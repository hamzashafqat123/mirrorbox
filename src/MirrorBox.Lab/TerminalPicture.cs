using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace MirrorBox.Lab;

/// <summary>Draws the output of a terminal, with the few colours that MirrorBox uses, as an SVG file.</summary>
internal static partial class TerminalPicture
{
    private const double CharWidth = 8.4;
    private const int LineHeight = 20;
    private const int Margin = 22;

    public static string Draw(string screen)
    {
        var lines = screen.TrimEnd().Split('\n').SelectMany(Wrap).ToList();
        var width = (int)(lines.Max(line => Escapes().Replace(line, "").Length) * CharWidth) + 2 * Margin;
        var height = lines.Count * LineHeight + 2 * Margin;
        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" font-family=\"ui-monospace, 'Cascadia Mono', Consolas, Menlo, 'DejaVu Sans Mono', monospace\" font-size=\"14\">\n");
        svg.Append("<title>Four runs of MirrorBox in a terminal</title>\n");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"{width}\" height=\"{height}\" rx=\"10\" fill=\"#0b1f1d\"/>\n");
        for (var i = 0; i < lines.Count; i++)
        {
            var y = Margin + i * LineHeight + 14;
            var column = 0;
            var style = "";
            foreach (var piece in Escapes().Split(lines[i]))
            {
                if (piece.StartsWith('\u001b'))
                {
                    style = piece;
                }
                else if (piece.Length > 0)
                {
                    if (piece.Trim().Length > 0)
                    {
                        // The width is fixed, so columns stay in line with every font.
                        svg.Append(CultureInfo.InvariantCulture, $"<text xml:space=\"preserve\" x=\"{Margin + column * CharWidth:0.0}\" y=\"{y}\" textLength=\"{piece.Length * CharWidth:0.0}\" {Look(style)}>{SecurityElement.Escape(piece)}</text>\n");
                    }

                    column += piece.Length;
                }
            }
        }

        return svg.Append("</svg>\n").ToString();
    }

    /// <summary>Breaks long lines at a space, as a narrow terminal would. Only lines without colour changes near the end are this long.</summary>
    private static IEnumerable<string> Wrap(string line)
    {
        const int most = 104;
        while (Escapes().Replace(line, "").Length > most)
        {
            var hidden = line.Length - Escapes().Replace(line, "").Length;
            var cut = line.LastIndexOf(' ', Math.Min(line.Length - 1, most + hidden));
            yield return line[..cut];
            line = line[(cut + 1)..];
        }

        yield return line;
    }

    private static string Look(string style) => style switch
    {
        "\u001b[1m" => "fill=\"#ffffff\" font-weight=\"700\"",
        "\u001b[2m" => "fill=\"#8fa9a5\"",
        "\u001b[31m" => "fill=\"#ff8a7d\"",
        "\u001b[32m" => "fill=\"#7ddfb3\"",
        "\u001b[33m" => "fill=\"#f3cf7a\"",
        _ => "fill=\"#e9e5dc\"",
    };

    [GeneratedRegex("(\u001b\\[[0-9]+m)")]
    private static partial Regex Escapes();
}
