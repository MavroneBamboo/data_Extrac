using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

public static class ReportPdfExporter
{
    private const double PageWidth = 595;
    private const double PageHeight = 842;
    private const double Margin = 40;
    private const double ContentWidth = PageWidth - Margin * 2;
    private static readonly string Navy = "0.09 0.18 0.35";
    private static readonly string Blue = "0.16 0.34 0.84";
    private static readonly string Muted = "0.36 0.42 0.52";

    public static void Export(string path, IReadOnlyCollection<StudentRecord> sourceRecords)
    {
        var records = sourceRecords.ToList();
        if (records.Count == 0) throw new InvalidOperationException("There are no extracted forms to report.");

        var courses = new[] { "G2", "G3", "A LEVEL", "Unclear / other" }
            .Select(level =>
            {
                var group = records.Where(record => level == "Unclear / other"
                    ? Level(record.CourseOffered) is not ("G2" or "G3" or "A LEVEL")
                    : Level(record.CourseOffered) == level).ToList();
                var inferred = group.Count(record => Decision(record.AcceptanceDecision) == "Unclear" && string.IsNullOrWhiteSpace(record.SubjectChoices));
                return new CourseRow(level, group.Count,
                    group.Count(record => Decision(record.AcceptanceDecision) == "Accept"),
                    group.Count(record => Decision(record.AcceptanceDecision) == "Reject"),
                    inferred,
                    group.Count(record => Decision(record.AcceptanceDecision) == "Unclear" && !string.IsNullOrWhiteSpace(record.SubjectChoices)));
            }).Where(row => row.Forms > 0 || row.Level != "Unclear / other").ToList();

        var subjects = records.SelectMany(record =>
        {
            var level = Level(record.CourseOffered);
            if (level is not ("G2" or "G3" or "A LEVEL")) return Enumerable.Empty<(Guid Id, string Level, string Subject, string Category)>();
            var raw = (record.SubjectChoices ?? "").Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return raw.Select((value, index) => SubjectNormalizer.Normalize(value, level, ExtractSlot(value, index + 1), record.GuideVersion))
                .Where(subject => subject is not null)
                .Select(subject => (Id: record.Id, Level: level, Subject: ReportSubject(subject!)!, Category: SubjectNormalizer.Category(subject, level)));
        }).DistinctBy(item => (item.Id, item.Level, item.Subject, item.Category))
          .GroupBy(item => (item.Subject, item.Category))
          .Select(group => new SubjectRow(group.Key.Subject, group.Key.Category,
              group.Count(item => item.Level == "G2"), group.Count(item => item.Level == "G3"),
              group.Count(item => item.Level == "A LEVEL")))
          .OrderByDescending(row => row.All).ThenBy(row => row.Subject, StringComparer.OrdinalIgnoreCase).ToList();

        var unrecognized = records.SelectMany(record => (record.SubjectChoices ?? "")
                .Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select((value, index) => (record.Id, Level: Level(record.CourseOffered), Subject: SubjectNormalizer.Normalize(value, Level(record.CourseOffered), ExtractSlot(value, index + 1), record.GuideVersion))))
            .Count(item => item.Subject is null);
        var subjectsWithoutCourseLevel = records.Where(record => Level(record.CourseOffered) is not ("G2" or "G3" or "A LEVEL"))
            .Sum(record => (record.SubjectChoices ?? "").Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length);        var sourceCount = records.Select(record => record.SourceFile).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

        var pages = new List<PdfCanvas>();
        var first = new PdfCanvas();
        pages.Add(first);
        DrawFirstPage(first, records, courses, sourceCount);

        var rowsPerPage = 22;
        var subjectChunks = subjects.Chunk(rowsPerPage).ToList();
        if (subjectChunks.Count == 0) subjectChunks.Add([]);
        for (var index = 0; index < subjectChunks.Count; index++)
        {
            var page = new PdfCanvas();
            pages.Add(page);
            DrawSubjectPage(page, subjectChunks[index], index + 1, subjectChunks.Count, unrecognized, subjectsWithoutCourseLevel, records);
        }

        File.WriteAllBytes(path, BuildPdf(pages));
    }

    private static void DrawFirstPage(PdfCanvas page, IReadOnlyCollection<StudentRecord> records, IReadOnlyList<CourseRow> courses, int sourceCount)
    {
        page.Text(Margin, 44, "VISUAL TALLY  |  AY2027 ACCEPTANCE FORMS", 9, Blue, bold: true);
        page.Text(Margin, 78, "Course offers, decisions & subject choices", 23, Navy, bold: true);
        page.Text(Margin, 101, $"Source documents: {sourceCount}  |  Aggregate counts from extracted records", 9, Muted);

        var withSubjects = records.Count(record => !string.IsNullOrWhiteSpace(record.SubjectChoices));
        var cards = new[] { (records.Count, "forms in report"), (withSubjects, "forms with subject entries"), (records.Count - withSubjects, "blank subject boxes") };
        var cardGap = 9d;
        var cardWidth = (ContentWidth - cardGap * 2) / 3;
        for (var index = 0; index < cards.Length; index++)
        {
            var x = Margin + index * (cardWidth + cardGap);
            page.Rect(x, 118, cardWidth, 61, "0.95 0.97 1.00", "0.81 0.86 0.97");
            page.Text(x + 11, 149, cards[index].Item1.ToString("N0"), 22, Blue, bold: true);
            page.Text(x + 11, 168, cards[index].Item2, 9, Muted);
        }

        page.Text(Margin, 207, "Course offered by Prison School", 15, Navy, bold: true);
        var offerRows = courses.Select(row => new[] { row.Level, row.Forms.ToString("N0"), Percent(row.Forms, records.Count) }).ToList();
        offerRows.Add(["Total offered", records.Count.ToString("N0"), ""]);
        DrawTable(page, 222, ["Offered level", "Forms", "Share"], [310, 100, 105], offerRows,
            [1, 2], 22, 9);

        var afterOffers = 222 + 26 + offerRows.Count * 22 + 20;
        page.Text(Margin, afterOffers, "Acceptance decision by offered level", 15, Navy, bold: true);
        var decisionRows = courses.Select(row => new[]
        {
            row.Level, row.Accepted.ToString("N0"), row.RejectedMarked.ToString("N0"), row.RejectedInferred.ToString("N0"),
            row.Unclear.ToString("N0"), row.Forms.ToString("N0")
        }).ToList();
        decisionRows.Add(["Total", courses.Sum(row => row.Accepted).ToString("N0"), courses.Sum(row => row.RejectedMarked).ToString("N0"),
            courses.Sum(row => row.RejectedInferred).ToString("N0"), courses.Sum(row => row.Unclear).ToString("N0"), records.Count.ToString("N0")]);
        var tableTop = afterOffers + 15;
        DrawTable(page, tableTop, ["Offered level", "Accepted", "Rejected: explicit", "Rejected: inferred", "Unclear", "Forms"],
            [104, 67, 91, 93, 72, 88], decisionRows, [1, 2, 3, 4, 5], 23, 8);

        var noteTop = tableTop + 26 + decisionRows.Count * 23 + 11;
        var noteLines = new[]
        {
            "Decision rule: Clear Accept/Reject readings are counted as explicit. Where a decision is unclear and subject choices are blank,",
            "the form is counted separately as an inferred rejection using the user-provided estimate that blank subject boxes are rejected",
            "about 99% of the time. This inference does not overwrite the extracted decision. Needs-review counts remain visible above."
        }.SelectMany(line => Wrap(line, 118)).ToList();
        var noteHeight = 18 + noteLines.Count * 13;
        page.Rect(Margin, noteTop, ContentWidth, noteHeight, "1.00 0.97 0.89", "0.93 0.67 0.16");
        for (var i = 0; i < noteLines.Count; i++) page.Text(Margin + 12, noteTop + 17 + i * 13, noteLines[i], 8.3, "0.36 0.29 0.16", bold: i == 0);

        page.Text(Margin, noteTop + noteHeight + 16, "Subject counts on the next page are form-level counts. A form can contribute to multiple subject rows.", 8, Muted);
        page.Text(Margin, 800, $"Prepared {DateTime.Now:d MMMM yyyy}  |  Dashboard totals include unverified records", 8, Muted);
    }

    private static void DrawSubjectPage(PdfCanvas page, IReadOnlyList<SubjectRow> subjects, int pageIndex, int pageCount,
        int unrecognized, int subjectsWithoutCourseLevel, IReadOnlyCollection<StudentRecord> records)
    {
        page.Text(Margin, 44, "SUBJECT COUNTS BY OFFERED LEVEL", 9, Blue, bold: true);
        page.Text(Margin, 78, pageCount > 1 ? $"What students selected (continued {pageIndex}/{pageCount})" : "What students selected", 23, Navy, bold: true);
        page.Text(Margin, 101, "Counts are forms per subject row. Levels follow Course Offered by Prison School.", 9, Muted);
        var rows = subjects.Select(item => new[]
        {
            item.Subject, item.Category, item.G2.ToString("N0"), item.G3.ToString("N0"), item.ALevel.ToString("N0"), item.All.ToString("N0")
        }).ToList();
        DrawTable(page, 118, ["Subject", "Type", "G2", "G3", "A LEVEL", "All levels"], [190, 78, 46, 46, 58, 70], rows, [2, 3, 4, 5], 25, 9);

        var tableBottom = 118 + 26 + rows.Count * 25;
        var notesTop = Math.Min(tableBottom + 18, 730);
        var aLevelDetails = records.SelectMany(record =>
                Level(record.CourseOffered) == "A LEVEL"
                    ? (record.SubjectChoices ?? "").Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select((subject, index) => SubjectNormalizer.Normalize(subject, "A LEVEL", ExtractSlot(subject, index + 1), record.GuideVersion)).Where(subject => subject is not null).Select(subject => (record.Id, Subject: subject!))
                    : Enumerable.Empty<(Guid Id, string Subject)>())
            .DistinctBy(item => item)
            .GroupBy(item => item.Subject, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Subject: group.Key, Count: group.Count()))
            .OrderByDescending(item => item.Count).ThenBy(item => item.Subject, StringComparer.OrdinalIgnoreCase).ToList();
        var detailsLine = aLevelDetails.Count == 0
            ? "No recognized A LEVEL subject details are available."
            : "A LEVEL detail: " + string.Join(", ", aLevelDetails.Select(item => $"{item.Count} {item.Subject}")) + ".";
        var noteLines = new[]
        {
            $"Unrecognized subject candidates excluded from subject totals: {unrecognized:N0}.",
            $"Subject entries without a classified G2, G3, or A LEVEL offer: {subjectsWithoutCourseLevel:N0}.",
            detailsLine,
            "Blank subject boxes are excluded from subject totals. Rejected-inference counts are shown separately on page 1."
        }.SelectMany(line => Wrap(line, 118)).ToList();
        var notesHeight = 18 + noteLines.Count * 13;
        page.Rect(Margin, notesTop, ContentWidth, notesHeight, "1.00 0.97 0.89", "0.93 0.67 0.16");
        for (var i = 0; i < noteLines.Count; i++) page.Text(Margin + 12, notesTop + 17 + i * 13, noteLines[i], 8.2, "0.36 0.29 0.16");
        page.Text(Margin, notesTop + notesHeight + 18, $"Prepared {DateTime.Now:d MMMM yyyy}  |  {records.Count:N0} aggregate form record(s); no names or prison numbers included", 8, Muted);
    }

    private static void DrawTable(PdfCanvas page, double top, IReadOnlyList<string> headers, IReadOnlyList<double> widths,
        IReadOnlyList<string[]> rows, IReadOnlyCollection<int> rightAlignedColumns, double rowHeight, double fontSize)
    {
        page.Rect(Margin, top, widths.Sum(), 26, Navy, Navy);
        var x = Margin;
        for (var column = 0; column < headers.Count; column++)
        {
            if (rightAlignedColumns.Contains(column)) page.TextRight(x + widths[column] - 8, top + 17, headers[column], fontSize, "1 1 1", bold: true);
            else page.Text(x + 7, top + 17, headers[column], fontSize, "1 1 1", bold: true);
            x += widths[column];
        }
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var rowTop = top + 26 + rowIndex * rowHeight;
            var isTotal = rowIndex == rows.Count - 1 && (rows[rowIndex][0].StartsWith("Total", StringComparison.OrdinalIgnoreCase));
            var fill = isTotal ? "0.91 0.94 0.98" : rowIndex % 2 == 0 ? "1 1 1" : "0.96 0.97 0.98";
            page.Rect(Margin, rowTop, widths.Sum(), rowHeight, fill, "0.84 0.87 0.91");
            x = Margin;
            for (var column = 0; column < headers.Count; column++)
            {
                var value = rows[rowIndex][column];
                if (rightAlignedColumns.Contains(column)) page.TextRight(x + widths[column] - 8, rowTop + 16, value, fontSize, Navy, bold: isTotal);
                else page.Text(x + 7, rowTop + 16, value, fontSize, Navy, bold: isTotal);
                x += widths[column];
            }
        }
    }

    private static int ExtractSlot(string value, int fallback) =>
        int.TryParse(Regex.Match(value, @"^\s*([1-6])\s*:").Groups[1].Value, out var slot) ? slot : fallback;

    private static string Level(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant().Replace('-', ' ');
        if (System.Text.RegularExpressions.Regex.IsMatch(normalized, @"\bA\s*LEVEL\b")) return "A LEVEL";
        var match = System.Text.RegularExpressions.Regex.Match(normalized, @"\bG\s*([123])\b");
        return match.Success ? "G" + match.Groups[1].Value : "Unclear / other";
    }

    private static string Decision(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "ACCEPT" => "Accept",
        "REJECT" => "Reject",
        _ => "Unclear"
    };

    private static string? ReportSubject(string? subject) => subject switch
    {
        "H2 Mathematics" => "Mathematics",
        "H1 Economics" => "Economics",
        "Mother Tongue - Chinese" or "Mother Tongue - Malay" or "Mother Tongue - Tamil" or "Mother Tongue - Urdu" => "Mother Tongue languages",
        _ => subject
    };

    private static string Percent(int count, int total) => total == 0 ? "0.0%" : (100d * count / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static IEnumerable<string> Wrap(string text, int maxCharacters)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var line = new StringBuilder();
        foreach (var word in words)
        {
            if (line.Length > 0 && line.Length + word.Length + 1 > maxCharacters)
            {
                yield return line.ToString();
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    private static byte[] BuildPdf(IReadOnlyList<PdfCanvas> pages)
    {
        var objects = new List<byte[]> { Array.Empty<byte>() };
        var pageObjectNumbers = Enumerable.Range(0, pages.Count).Select(index => 3 + index * 2).ToArray();
        var fontRegular = 3 + pages.Count * 2;
        var fontBold = fontRegular + 1;
        objects.Add(Ascii($"<< /Type /Catalog /Pages 2 0 R >>"));
        objects.Add(Ascii($"<< /Type /Pages /Kids [{string.Join(" ", pageObjectNumbers.Select(number => $"{number} 0 R"))}] /Count {pages.Count} >>"));

        for (var index = 0; index < pages.Count; index++)
        {
            var pageObject = pageObjectNumbers[index];
            var streamObject = pageObject + 1;
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Resources << /Font << /F1 {fontRegular} 0 R /F2 {fontBold} 0 R >> >> /Contents {streamObject} 0 R >>"));
            var stream = Ascii(pages[index].Content);
            objects.Add(Join(Ascii($"<< /Length {stream.Length} >>\nstream\n"), stream, Ascii("\nendstream")));
        }
        objects.Add(Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        objects.Add(Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>"));

        using var output = new MemoryStream();
        output.Write(Ascii("%PDF-1.4\n%AFER\n"));
        var offsets = new List<long> { 0 };
        for (var index = 1; index < objects.Count; index++)
        {
            offsets.Add(output.Position);
            output.Write(Ascii($"{index} 0 obj\n"));
            output.Write(objects[index]);
            output.Write(Ascii("\nendobj\n"));
        }
        var xrefOffset = output.Position;
        output.Write(Ascii($"xref\n0 {objects.Count}\n0000000000 65535 f \n"));
        for (var index = 1; index < objects.Count; index++) output.Write(Ascii($"{offsets[index]:D10} 00000 n \n"));
        output.Write(Ascii($"trailer\n<< /Size {objects.Count} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF"));
        return output.ToArray();
    }

    private static byte[] Join(params byte[][] arrays)
    {
        var bytes = new byte[arrays.Sum(array => array.Length)];
        var position = 0;
        foreach (var array in arrays) { Buffer.BlockCopy(array, 0, bytes, position, array.Length); position += array.Length; }
        return bytes;
    }

    private static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);

    private sealed record CourseRow(string Level, int Forms, int Accepted, int RejectedMarked, int RejectedInferred, int Unclear);
    private sealed record SubjectRow(string Subject, string Category, int G2, int G3, int ALevel)
    {
        public int All => G2 + G3 + ALevel;
    }

    private sealed class PdfCanvas
    {
        private readonly StringBuilder _content = new();
        public string Content => _content.ToString();

        public void Text(double x, double top, string value, double size, string color, bool bold = false)
        {
            var safe = PdfString(value);
            _content.Append("BT /").Append(bold ? "F2" : "F1").Append(' ').Append(F(size)).Append(" Tf ").Append(color)
                .Append(" rg 1 0 0 1 ").Append(F(x)).Append(' ').Append(F(PageHeight - top)).Append(" Tm (").Append(safe).Append(") Tj ET\n");
        }

        public void TextRight(double right, double top, string value, double size, string color, bool bold = false)
        {
            var width = value.Length * size * 0.53;
            Text(right - width, top, value, size, color, bold);
        }

        public void Rect(double x, double top, double width, double height, string fill, string stroke)
        {
            _content.Append(fill).Append(" rg ").Append(stroke).Append(" RG ").Append(F(x)).Append(' ')
                .Append(F(PageHeight - top - height)).Append(' ').Append(F(width)).Append(' ').Append(F(height)).Append(" re B\n");
        }

        private static string PdfString(string value)
        {
            var ascii = new string(value.Select(character => character switch
            {
                '\u2013' or '\u2014' => '-',
                '\u2018' or '\u2019' => '\'',
                '\u201c' or '\u201d' => '"',
                '\u2022' => '|',
                _ => character <= 127 ? character : '?'
            }).ToArray());
            return ascii.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);
        }

        private static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
