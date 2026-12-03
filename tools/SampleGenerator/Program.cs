using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

var outputRoot = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(Environment.CurrentDirectory, "sample-pdfs"));
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var individualFolder = Path.Combine(outputRoot, "individual");
var stitchedFolder = Path.Combine(outputRoot, "stitched");
Directory.CreateDirectory(individualFolder);
Directory.CreateDirectory(stitchedFolder);

var samples = Enumerable.Range(1, 10).Select(CreateSample).ToList();
for (var i = 0; i < samples.Count; i++)
{
    var path = Path.Combine(individualFolder, $"Sample{i + 1:000}.pdf");
    WritePdf(path, [samples[i]]);
}
WritePdf(Path.Combine(stitchedFolder, "Stitched_10_Forms.pdf"), samples);
Console.WriteLine($"Wrote {samples.Count} two-page single-form PDFs and one 20-page stitched PDF under {outputRoot}");

static SampleForm CreateSample(int number)
{
    var units = new[] { "C1", "C2", "C3" };
    var courses = new[]
    {
        ("G2 Level (NA level equivalent)", "G2 Level"),
        ("G3 Level (O level equivalent)", "G3 Level"),
        ("GCE A Level (SUSS part-time track)", "GCE A Level"),
        ("GCE A Level (Local University full-time track)", "GCE A Level")
    };
    var subjects = (number % 4) switch
    {
        1 => new[] { "English", "Mathematics", "Science (Physics)", "Principles of Accounts", "Humanities (SS and Geography)", "Computing" },
        2 => new[] { "English", "Mathematics", "Principles of Accounts", "Business Studies", "Economics", "Computing (G2)" },
        3 => new[] { "General Paper", "H2 Principles of Accounting", "H2 Management of Business", "H2 Mathematics", "H2 Economics", "Nil" },
        _ => new[] { "General Paper", "H2 Principles of Accounting", "H2 Management of Business", "H2 Mathematics", "H1 Economics", "H1 Chinese (optional)" }
    };
    var course = courses[(number - 1) % courses.Length];
    return new SampleForm(
        number,
        units[(number - 1) % units.Length],
        course.Item1,
        course.Item2,
        subjects,
        number % 3 == 0 ? $"TEST APPEAL ONLY {number:000}" : "None",
        number is 3 or 8 ? "reject" : "accept");
}

static void WritePdf(string path, IReadOnlyList<SampleForm> forms)
{
    using var pdf = new PdfDocument();
    pdf.Info.Title = "Synthetic AY2027 GCE Acceptance Form Test Data";
    foreach (var form in forms)
    {
        AddImagePage(pdf, MakePageImage(CreateFrontPage(form)));
        AddImagePage(pdf, MakePageImage(CreateGuidePage()));
    }
    pdf.Save(path);
}

static void AddImagePage(PdfDocument pdf, byte[] jpeg)
{
    var page = pdf.AddPage();
    page.Size = PdfSharp.PageSize.A4;
    using var image = XImage.FromStream(new MemoryStream(jpeg));
    using var graphics = XGraphics.FromPdfPage(page);
    graphics.DrawImage(image, 0, 0, page.Width, page.Height);
}

static byte[] MakePageImage(IReadOnlyList<string> lines)
{
    using var bitmap = new Bitmap(1240, 1754);
    using var graphics = Graphics.FromImage(bitmap);
    graphics.Clear(Color.White);
    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    using var titleFont = new Font("Arial", 34, FontStyle.Bold, GraphicsUnit.Pixel);
    using var headerFont = new Font("Arial", 28, FontStyle.Bold, GraphicsUnit.Pixel);
    using var textFont = new Font("Arial", 25, FontStyle.Regular, GraphicsUnit.Pixel);
    using var smallFont = new Font("Arial", 22, FontStyle.Regular, GraphicsUnit.Pixel);
    using var ink = new SolidBrush(Color.FromArgb(20, 28, 40));
    var y = 70;
    for (var i = 0; i < lines.Count; i++)
    {
        var line = lines[i];
        var font = i == 0 ? titleFont : i == 1 ? headerFont : line.StartsWith("TO BE FILLED", StringComparison.Ordinal) ? smallFont : textFont;
        graphics.DrawString(line, font, ink, 76, y);
        y += i < 2 ? 62 : 65;
    }
    using var stream = new MemoryStream();
    var encoder = ImageCodecInfo.GetImageEncoders().First(codec => codec.MimeType == "image/jpeg");
    using var parameters = new EncoderParameters(1);
    parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 94L);
    bitmap.Save(stream, encoder, parameters);
    return stream.ToArray();
}

static IReadOnlyList<string> CreateFrontPage(SampleForm form)
{
    var lines = new List<string>
    {
        "PRISON SCHOOL",
        "ACCEPTANCE FOR COURSE OFFERED IN PRISON AY2027",
        $"Institution: SAMPLE INSTITUTE",
        $"Correctional Unit: {form.Unit}",
        $"Name: TEST STUDENT {form.Number:000}",
        $"Prison No.: TEST-{form.Number:000}",
        $"Course Applied: {form.CourseApplied}",
        $"Course Offered by Prison School: {form.CourseOffered}",
        "Subject Choices",
    };
    lines.AddRange(form.Subjects.Select((subject, index) => $"{index + 1}: {subject}"));
    lines.Add($"Request / Appeal(s): {form.Appeal}");
    lines.Add("TO BE FILLED BY APPLICANT & WITNESSING OFFICER");
    lines.Add($"I [x] {form.Decision} / accept or reject the offer made by the Education Admissions Committee");
    lines.Add("Signature of Applicant: TEST SIGNATURE");
    lines.Add($"Date: 0{form.Number % 9 + 1}/03/2026");
    lines.Add($"Name & Signature of Witnessing Officer: TEST WITNESS {form.Number:000}");
    lines.Add($"Date: 1{form.Number % 9}/03/2026");
    return lines;
}

static IReadOnlyList<string> CreateGuidePage() =>
[
    "SUBJECT GUIDE - REVERSE SIDE",
    "G2 Level core subjects include English, Mathematics and Science.",
    "G3 Level core subjects include English, Mathematics and Principles of Accounts.",
    "GCE A Level options include General Paper and H2 subjects.",
    "These printed guide choices are not the applicant's selections.",
    "SYNTHETIC TEST PAGE - NO REAL STUDENT DATA"
];

sealed record SampleForm(int Number, string Unit, string CourseApplied, string CourseOffered,
    string[] Subjects, string Appeal, string Decision);
