using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using PdfPigDocument = UglyToad.PdfPig.PdfDocument;
using WindowsPdfDocument = Windows.Data.Pdf.PdfDocument;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

public sealed class DocumentExtractor
{
    private readonly DiagnosticLog log;
    private readonly SubjectOcrWorker subjectOcrWorker;

    public DocumentExtractor(DiagnosticLog log, string? subjectOcrRuntimeDirectory = null)
    {
        this.log = log;
        subjectOcrWorker = new SubjectOcrWorker(log, subjectOcrRuntimeDirectory);
    }

    public async Task<(int Forms, int NamesDetected)> CountNameFieldsAsync(string path, CancellationToken token)
    {
        using var pdf = PdfPigDocument.Open(path);
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var renderedPdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        var ocr = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new InvalidOperationException("Windows OCR is unavailable.");
        var forms = 0;
        var names = 0;
        try
        {
            for (var pageNo = 1; pageNo <= pdf.NumberOfPages; pageNo += 2)
            {
                token.ThrowIfCancellationRequested();
                using var page = renderedPdf.GetPage((uint)(pageNo - 1));
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var bounds = new BitmapBounds
                {
                    X = (uint)(decoder.PixelWidth * 0.15),
                    Y = (uint)(decoder.PixelHeight * 0.155),
                    Width = (uint)(decoder.PixelWidth * 0.38),
                    Height = (uint)(decoder.PixelHeight * 0.06)
                };
                var transform = new BitmapTransform { Bounds = bounds, InterpolationMode = BitmapInterpolationMode.Cubic };
                using var crop = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var text = Normalize((await ocr.RecognizeAsync(crop)).Text ?? "");
                if (!string.IsNullOrWhiteSpace(text)) names++;
                forms++;
            }
        }
        finally { GC.KeepAlive(renderedPdf); }
        return (forms, names);
    }

    public async Task<int> ExportCourseOfferedCropsAsync(string path, string outputDirectory, CancellationToken token)
    {
        var pdf = PdfPigDocument.Open(path);
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var renderedPdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(outputDirectory));
        var count = 0;
        try
        {
            for (var pageNo = 1; pageNo <= pdf.NumberOfPages; pageNo += 2)
            {
                token.ThrowIfCancellationRequested();
                using var page = renderedPdf.GetPage((uint)(pageNo - 1));
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var crop = await CropCourseCellAsync(decoder);
                var file = await folder.CreateFileAsync($"Course_{count + 1:D3}.png", CreationCollisionOption.ReplaceExisting);
                using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                    encoder.SetSoftwareBitmap(crop);
                    await encoder.FlushAsync();
                }
                crop.Dispose();
                count++;
            }
        }
        finally { GC.KeepAlive(renderedPdf); pdf.Dispose(); }
        return count;
    }

    public async Task<string> ExtractCourseOfferedFromPageAsync(string path, int pageNo, CancellationToken token)
    {
        using var pdf = PdfPigDocument.Open(path);
        if (pageNo < 1 || pageNo > pdf.NumberOfPages) throw new ArgumentOutOfRangeException(nameof(pageNo));
        var embedded = pdf.GetPage(pageNo).Text ?? "";
        var ocr = OcrEngine.TryCreateFromUserProfileLanguages();
        if (ocr is null) return GetCourseOffered(embedded);
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var renderedPdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        try
        {
            var recognized = await RecognizePageAsync(renderedPdf, ocr, pageNo - 1, token);
            var course = GetCourseOffered(recognized.Text.Length > embedded.Length ? recognized.Text : embedded);
            if (!string.IsNullOrWhiteSpace(course)) return course;

            // The form places the offered course in a fixed right-hand table cell.
            // OCR that cell alone when full-page reading loses the small G1/G2/G3 value.
            using var page = renderedPdf.GetPage((uint)(pageNo - 1));
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream);
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var crop = await CropCourseCellAsync(decoder);
            var croppedText = (await ocr.RecognizeAsync(crop)).Text ?? "";
            return NormalizeCourseOfferedCell(croppedText, offeredCell: true);
        }
        finally { GC.KeepAlive(renderedPdf); }
    }

    public async Task<IReadOnlyDictionary<int, string>> ExtractPrisonNumbersAsync(string path, CancellationToken token,
        IReadOnlyCollection<int>? requestedPages = null)
    {
        using var pdf = PdfPigDocument.Open(path);
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var renderedPdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        var ocr = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new InvalidOperationException("Windows OCR is unavailable.");
        var values = new Dictionary<int, string>();
        try
        {
            var pageNumbers = requestedPages?.Order().ToArray()
                ?? Enumerable.Range(1, pdf.NumberOfPages).Where(pageNo => pageNo % 2 == 1).ToArray();
            foreach (var pageNo in pageNumbers)
            {
                token.ThrowIfCancellationRequested();
                if (pageNo < 1 || pageNo > pdf.NumberOfPages) continue;
                values[pageNo] = await RecognizePrisonNumberCellAsync(renderedPdf, ocr, pageNo - 1, token);
            }
        }
        finally { GC.KeepAlive(renderedPdf); }
        return values;
    }

    private static async Task<string> RecognizePrisonNumberCellAsync(WindowsPdfDocument pdf, OcrEngine ocr,
        int pageIndex, CancellationToken token)
    {
        using var page = pdf.GetPage((uint)pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var bounds = new BitmapBounds
        {
            X = (uint)(decoder.PixelWidth * 0.54),
            Y = (uint)(decoder.PixelHeight * 0.18),
            Width = (uint)(decoder.PixelWidth * 0.40),
            Height = (uint)(decoder.PixelHeight * 0.07)
        };
        var transform = new BitmapTransform { Bounds = bounds, InterpolationMode = BitmapInterpolationMode.Cubic };
        using var crop = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return ((await ocr.RecognizeAsync(crop)).Text ?? "").Trim();
    }

    private static Task<SoftwareBitmap> CropCourseCellAsync(BitmapDecoder decoder)
    {
        var bounds = new BitmapBounds
        {
            // Include the full printed Course Offered row. The former crop began
            // at 24% page height, clipping the top of the G2/G3 text on scanned
            // forms and causing correctly printed levels to be reported unclear.
            X = (uint)(decoder.PixelWidth * 0.60),
            Y = (uint)(decoder.PixelHeight * 0.15),
            Width = (uint)(decoder.PixelWidth * 0.38),
            Height = (uint)(decoder.PixelHeight * 0.18)
        };
        var transform = new BitmapTransform { Bounds = bounds, InterpolationMode = BitmapInterpolationMode.Cubic };
        return decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask();
    }

    public async Task<string?> RenderPagePreviewAsync(string path, int pageNo, CancellationToken token)
    {
        if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || pageNo < 1)
            return null;

        token.ThrowIfCancellationRequested();
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var pdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        if (pageNo > pdf.PageCount) return null;

        using var page = pdf.GetPage((uint)(pageNo - 1));
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();

        var previewDirectory = Path.Combine(Path.GetTempPath(), "AcceptanceFormExtractor", "previews");
        Directory.CreateDirectory(previewDirectory);
        var previewPath = Path.Combine(previewDirectory, $"{Guid.NewGuid():N}.png");
        var previewFolder = await StorageFolder.GetFolderFromPathAsync(previewDirectory);
        var previewFile = await previewFolder.CreateFileAsync(Path.GetFileName(previewPath), CreationCollisionOption.ReplaceExisting);
        using (var output = await previewFile.OpenAsync(FileAccessMode.ReadWrite))
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
        }
        return previewPath;
    }

    public async Task<string?> RenderReviewAreaPreviewAsync(string path, int pageNo, string area, CancellationToken token)
    {
        if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || pageNo < 1)
            return null;

        token.ThrowIfCancellationRequested();
        var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var pdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        if (pageNo > pdf.PageCount) return null;

        using var page = pdf.GetPage((uint)(pageNo - 1));
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var bounds = area switch
        {
            "subject" => new BitmapBounds
            {
                X = (uint)(decoder.PixelWidth * 0.03), Y = (uint)(decoder.PixelHeight * 0.21),
                Width = (uint)(decoder.PixelWidth * 0.94), Height = (uint)(decoder.PixelHeight * 0.30)
            },
            "course" => new BitmapBounds
            {
                X = (uint)(decoder.PixelWidth * 0.38), Y = (uint)(decoder.PixelHeight * 0.12),
                Width = (uint)(decoder.PixelWidth * 0.59), Height = (uint)(decoder.PixelHeight * 0.16)
            },
            "decision" => new BitmapBounds
            {
                X = (uint)(decoder.PixelWidth * 0.02), Y = (uint)(decoder.PixelHeight * 0.60),
                Width = (uint)(decoder.PixelWidth * 0.96), Height = (uint)(decoder.PixelHeight * 0.29)
            },
            _ => throw new ArgumentOutOfRangeException(nameof(area))
        };
        var transform = new BitmapTransform { Bounds = bounds, InterpolationMode = BitmapInterpolationMode.Cubic };
        using var crop = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);

        var previewDirectory = Path.Combine(Path.GetTempPath(), "AcceptanceFormExtractor", "previews");
        Directory.CreateDirectory(previewDirectory);
        var previewPath = Path.Combine(previewDirectory, $"{Guid.NewGuid():N}.png");
        var previewFolder = await StorageFolder.GetFolderFromPathAsync(previewDirectory);
        var previewFile = await previewFolder.CreateFileAsync(Path.GetFileName(previewPath), CreationCollisionOption.ReplaceExisting);
        using (var output = await previewFile.OpenAsync(FileAccessMode.ReadWrite))
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(crop);
            await encoder.FlushAsync();
        }
        return previewPath;
    }

    public async Task<IReadOnlyList<StudentRecord>> ExtractAsync(string path, int pagesPerForm, CancellationToken token,
        IProgress<ExtractionProgress>? progress = null)
    {
        if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(new ExtractionProgress(20, "Reading Word form"));
            var text = ExtractDocxText(path);
            var record = ParseForm([new PageText(0, text, "DOCX text", GuideVersion: GuideVersionDetector.Detect(text))], Path.GetFileName(path), path);
            progress?.Report(new ExtractionProgress(100, "Finished reading Word form"));
            return [record];
        }
        if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return await ExtractPdfAsync(path, pagesPerForm, token, progress);
        throw new NotSupportedException("Choose a PDF or DOCX file.");
    }

    private async Task<IReadOnlyList<StudentRecord>> ExtractPdfAsync(string path, int pagesPerForm, CancellationToken token,
        IProgress<ExtractionProgress>? progress)
    {
        progress?.Report(new ExtractionProgress(0, "Opening PDF"));
        var pdf = PdfPigDocument.Open(path);
        var count = pdf.NumberOfPages;
        var pages = new List<PageText>(count);
        var documentGuideVersion = "unresolved";
        OcrEngine? ocr = null;
        WindowsPdfDocument? renderedPdf = null;
        try
        {
            ocr = OcrEngine.TryCreateFromUserProfileLanguages();
            var storageFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            renderedPdf = await WindowsPdfDocument.LoadFromFileAsync(storageFile);
        }
        catch (Exception ex)
        {
            log.Write($"Offline OCR initialization unavailable ({ex.GetType().Name}); using embedded PDF text where present.");
        }

        try
        {
            var skipRepeatedGuidePages = pagesPerForm is 0 or 2;
            for (var pageNo = 1; pageNo <= count; pageNo++)
            {
                token.ThrowIfCancellationRequested();
                if (skipRepeatedGuidePages && pageNo % 2 == 0)
                {
                    if (pageNo == 2)
                    {
                        var guideText = pdf.GetPage(pageNo).Text ?? "";
                        if (guideText.Length < 120 && renderedPdf is not null && ocr is not null)
                        {
                            var recognizedGuide = await RecognizePageAsync(renderedPdf, ocr, pageNo - 1, token);
                            if (recognizedGuide.Text.Length > guideText.Length) guideText = recognizedGuide.Text;
                        }
                        documentGuideVersion = GuideVersionDetector.Detect(guideText);
                        log.Write($"Typed guide classification: {documentGuideVersion}.");
                    }
                    pages.Add(new PageText(pageNo, "", "Repeated typed subject guide skipped", GuideVersion: documentGuideVersion));
                    progress?.Report(new ExtractionProgress((int)Math.Round(pageNo * 60.0 / count), $"Reading PDF page {pageNo:N0} of {count:N0}"));
                    continue;
                }
                var embedded = pdf.GetPage(pageNo).Text ?? "";
                var recognizedPage = renderedPdf is not null && ocr is not null
                    ? await RecognizePageAsync(renderedPdf, ocr, pageNo - 1, token)
                    : null;
                var recognized = recognizedPage?.Text ?? "";
                var useOcr = recognized.Length > embedded.Length;
                var text = useOcr ? recognized : embedded;
                pages.Add(new PageText(pageNo, text, useOcr ? "Windows OCR" : "PDF text",
                    SpatialFields: useOcr ? recognizedPage?.Fields : null, GuideVersion: documentGuideVersion));
                log.Write($"PDF page {pageNo}/{count}: {(useOcr ? "OCR" : "embedded text")}, {Math.Max(embedded.Length, recognized.Length)} characters.");
                progress?.Report(new ExtractionProgress((int)Math.Round(pageNo * 60.0 / count), $"Reading PDF page {pageNo:N0} of {count:N0}"));
            }
        }
        finally { GC.KeepAlive(renderedPdf); }

        if (documentGuideVersion != "unresolved")
            pages = pages.Select(page => page.PageNo % 2 == 1 ? page with { GuideVersion = documentGuideVersion } : page).ToList();

        var effectivePagesPerForm = pagesPerForm > 0 ? pagesPerForm : count % 2 == 0 ? 2 : 0;
        var groups = GroupForms(pages, effectivePagesPerForm);
        log.Write($"PDF segmentation completed: {count} page(s), {groups.Count} form(s).");
        if (renderedPdf is not null && ocr is not null)
        {
            var courseCellsRead = 0;
            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                token.ThrowIfCancellationRequested();
                if (group[0].PageNo > 0)
                {
                    var headerCells = await RecognizePrintedIdentityCellsAsync(renderedPdf, ocr, group[0].PageNo - 1,
                        group[0].SpatialFields, token);
                    group[0] = group[0] with
                    {
                        InstitutionCell = headerCells.Institution,
                        CorrectionalUnitCell = headerCells.CorrectionalUnit,
                        StudentNameCell = headerCells.StudentName,
                        PrisonNumberCell = headerCells.PrisonNumber,
                        CourseAppliedCell = headerCells.CourseApplied
                    };

                    var current = group[0].SpatialFields is { } spatial
                        ? NormalizeCourseOffered(spatial.CourseOffered)
                        : "";
                    if (string.IsNullOrWhiteSpace(current)) current = GetCourseOffered(group[0].Text);
                    if (string.IsNullOrWhiteSpace(current))
                    {
                        var cellText = await RecognizeCourseOfferedCellAsync(renderedPdf, ocr, group[0].PageNo - 1, token);
                        if (NormalizeCourseOfferedCell(cellText, offeredCell: true).Length > 0)
                        {
                            group[0] = group[0] with { CourseOfferedCell = cellText };
                            courseCellsRead++;
                        }
                    }
                }
                progress?.Report(new ExtractionProgress(60 + (int)Math.Round((index + 1) * 10.0 / Math.Max(1, groups.Count)), "Checking course offered"));
            }
            log.Write($"Dedicated Course Offered cell OCR recovered {courseCellsRead} previously unreadable level(s).");
        }
        if (groups.Any(group => group[0].PageNo > 0))
        {
            try
            {
                var frontPages = groups.Select(group => group[0].PageNo)
                    .Where(pageNo => pageNo > 0).Distinct().ToArray();
                progress?.Report(new ExtractionProgress(70, "Reading handwritten subject choices"));
                var subjectProgress = new Progress<ExtractionProgress>(item => progress?.Report(
                    new ExtractionProgress(70 + (int)Math.Round(Math.Clamp(item.Percent, 0, 100) * 0.27), item.Message)));
                var recognizedSubjects = await subjectOcrWorker.RecognizeWithProgressAsync(path, frontPages, token, progress: subjectProgress);
                foreach (var group in groups)
                {
                    if (group[0].PageNo > 0 && recognizedSubjects.TryGetValue(group[0].PageNo, out var pageResult))
                    {
                        group[0] = group[0] with
                        {
                            SubjectText = string.Join("; ", pageResult.Choices),
                            SubjectConfidence = pageResult.Confidence,
                            SubjectMinimumConfidence = pageResult.MinimumConfidence,
                            RecognizedDecision = pageResult.Decision,
                            AcceptScore = pageResult.AcceptScore,
                            RejectScore = pageResult.RejectScore,
                            SubjectRowConfidences = pageResult.RowConfidences?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [],
                            SubjectRowEvidenceBoxes = pageResult.RowEvidenceBoxes?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [],
                            DecisionEvidenceBox = pageResult.DecisionEvidenceBox ?? [],
                            RecognitionModelVersion = "PP-OCRv5-mobile-rec"
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Write($"Offline subject-recognition stage failed ({ex.GetType().Name}); subject fields need manual review.");
            }
        }
        progress?.Report(new ExtractionProgress(98, "Preparing extracted forms"));
        var records = groups.Select(group =>
        {
            var record = ParseForm(group, Path.GetFileName(path), path);
            record.FirstPage = group[0].PageNo;
            record.LastPage = group[^1].PageNo;
            return record;
        }).ToList();
        progress?.Report(new ExtractionProgress(100, "Finished this document"));
        return records;
    }

    private static async Task<RecognizedPage> RecognizePageAsync(WindowsPdfDocument pdf, OcrEngine ocr, int pageIndex, CancellationToken token)
    {
        using var page = pdf.GetPage((uint)pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        var result = await ocr.RecognizeAsync(bitmap);
        token.ThrowIfCancellationRequested();
        return new RecognizedPage(result.Text ?? "", ExtractSpatialFields(result, bitmap.PixelWidth, bitmap.PixelHeight));
    }

    private static async Task<string> RecognizeCourseOfferedCellAsync(WindowsPdfDocument pdf, OcrEngine ocr, int pageIndex, CancellationToken token)
    {
        using var page = pdf.GetPage((uint)pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var crop = await CropCourseCellAsync(decoder);
        return (await ocr.RecognizeAsync(crop)).Text ?? "";
    }

    private static async Task<PrintedIdentityCells> RecognizePrintedIdentityCellsAsync(
        WindowsPdfDocument pdf, OcrEngine ocr, int pageIndex, SpatialFields? anchors, CancellationToken token)
    {
        using var page = pdf.GetPage((uint)pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        token.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);

        async Task<string> ReadCell(double valueStartX, double valueEndX, double? centerY, double height)
        {
            if (centerY is not { } center) return "";
            // Use the printed table divider as the crop boundary. OCR label boxes
            // can cross that divider and clip the first character of the value.
            var left = Math.Clamp(valueStartX, 0, valueEndX - 0.025);
            var width = valueEndX - left;
            var top = Math.Clamp(center - height / 2, 0, 1 - height);
            var bounds = new BitmapBounds
            {
                X = (uint)(decoder.PixelWidth * left),
                Y = (uint)(decoder.PixelHeight * top),
                Width = (uint)(decoder.PixelWidth * width),
                Height = (uint)(decoder.PixelHeight * height)
            };
            var transform = new BitmapTransform { Bounds = bounds, InterpolationMode = BitmapInterpolationMode.Cubic };
            using var crop = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            token.ThrowIfCancellationRequested();
            return (await ocr.RecognizeAsync(crop)).Text ?? "";
        }

        // The form is a fixed printed table. Read each value cell independently so
        // OCR cannot absorb adjacent labels or values from neighboring rows.
        // The first two columns are fixed by the printed template; anchors supply
        // the row position, not the crop's horizontal boundary.
        var institutionRowY = anchors?.InstitutionCenterY ?? anchors?.CorrectionalUnitCenterY;
        var prisonNumberCrops = string.Join("\n",
            await ReadCell(0.680, 0.990, anchors?.PrisonNumberCenterY, 0.070),
            await ReadCell(0.640, 0.990, anchors?.PrisonNumberCenterY, 0.070));
        return new PrintedIdentityCells(
            await ReadCell(0.145, 0.535, institutionRowY, 0.040),
            await ReadCell(0.720, 0.990, institutionRowY, 0.045),
            await ReadCell(0.145, 0.535, anchors?.NameCenterY, 0.047),
            prisonNumberCrops,
            await ReadCell(0.145, 0.535, anchors?.CourseAppliedCenterY, 0.045));
    }

    private static string NormalizeHeaderCell(string value, int maxLength)
    {
        value = Normalize(value).Trim(' ', ':', '.', '-', '_');
        if (value.Length == 0 || value.Length > maxLength ||
            Regex.IsMatch(value, @"(?i)institution|correctional|course\s*applied|subject\s*choices|prison\s*no|\bname\b|prison\s*school|acceptance|course\s*offered"))
            return "";
        return value;
    }

    private static string NormalizeInstitutionCode(string value)
    {
        var code = Regex.Replace(NormalizeHeaderCell(value, 12).ToUpperInvariant(), @"\s+", "");
        if (Regex.IsMatch(code, @"^[A-Z]{1,3}\d{1,2}$")) return code;
        // Institution identifiers on these forms are letter-plus-number codes;
        // OCR often reads a final 1 as I or L.
        if (Regex.IsMatch(code, @"^[A-Z]{1,3}[IL]$")) return code[..^1] + "1";
        return "";
    }

    private static SpatialFields ExtractSpatialFields(OcrResult result, int imageWidth, int imageHeight)
    {
        var words = result.Lines.SelectMany((line, lineIndex) => line.Words.Select(word => new OcrToken(
            word.Text.Trim(), NormalizeOcrToken(word.Text),
            word.BoundingRect.X / imageWidth,
            word.BoundingRect.Y / imageHeight,
            (word.BoundingRect.X + word.BoundingRect.Width) / imageWidth,
            (word.BoundingRect.Y + word.BoundingRect.Height) / imageHeight,
            lineIndex))).Where(word => word.Text.Length > 0).ToList();

        double? FindY(Func<OcrToken, bool> predicate) => words.Where(predicate)
            .Select(word => (double?)((word.Top + word.Bottom) / 2)).Order().FirstOrDefault();

        var institutionLabelWord = words.Where(word => word.Normalized.StartsWith("instit", StringComparison.Ordinal) &&
                                                        word.Left < 0.24 && word.Top < 0.25)
            .OrderBy(word => word.Top).FirstOrDefault();
        var correctionalLabelWord = words.Where(word => word.Normalized.StartsWith("correction", StringComparison.Ordinal) &&
                                                         word.Left is > 0.48 and < 0.76 && word.Top < 0.25)
            .OrderBy(word => word.Top).FirstOrDefault();
        var unitLabelWord = words.Where(word => word.Normalized.StartsWith("unit", StringComparison.Ordinal) &&
                                                 word.Left is > 0.48 and < 0.76 && word.Top < 0.25)
            .OrderBy(word => word.Top).FirstOrDefault();
        // The first line of this wrapped label shares the row baseline with the
        // value. Averaging both label lines moves the crop down and can miss it.
        double? correctionalUnitY = correctionalLabelWord is not null
            ? (correctionalLabelWord.Top + correctionalLabelWord.Bottom) / 2
            : unitLabelWord is not null ? (unitLabelWord.Top + unitLabelWord.Bottom) / 2 : null;
        var correctionalUnitValueStartX = words.Where(word => word.Left is > 0.48 and < 0.76 && word.Top < 0.25 &&
                                                               (word.Normalized.StartsWith("correction", StringComparison.Ordinal) ||
                                                                word.Normalized.StartsWith("unit", StringComparison.Ordinal)))
            .Select(word => (double?)word.Right).Max();
        if (correctionalUnitValueStartX is not null) correctionalUnitValueStartX += 0.002;
        double? institutionValueStartX = institutionLabelWord is null ? null : institutionLabelWord.Right + 0.002;
        double? institutionY = institutionLabelWord is null
            ? correctionalUnitY
            : (institutionLabelWord.Top + institutionLabelWord.Bottom) / 2;
        var prisonLabelMatch = words.Where(word => word.Normalized.StartsWith("prison", StringComparison.Ordinal) &&
                                                    word.Left > 0.50 && word.Top is > 0.10 and < 0.30)
            .Select(prisonWord => new
            {
                Prison = prisonWord,
                No = prisonWord.Normalized.StartsWith("prisonno", StringComparison.Ordinal)
                    ? prisonWord
                    : words.Where(word => word.Normalized.StartsWith("no", StringComparison.Ordinal) &&
                                          word.Left > prisonWord.Left &&
                                          Math.Abs((word.Top + word.Bottom - prisonWord.Top - prisonWord.Bottom) / 2) < 0.025)
                        .OrderBy(word => word.Left).FirstOrDefault()
            })
            .Where(match => match.No is not null)
            .OrderBy(match => match.Prison.Top).FirstOrDefault();
        // The page heading also contains “Prison School”. Require the adjacent
        // “No.” label (or a combined “PrisonNo” OCR token) so it cannot anchor
        // the ID crop on the Correctional Unit row above the actual number.
        var prisonLabelWord = prisonLabelMatch?.Prison;
        var noLabelWord = prisonLabelMatch?.No;
        double? prisonNumberValueStartX = prisonLabelWord is null ? null : Math.Max(prisonLabelWord.Right, noLabelWord?.Right ?? 0) + 0.002;
        var prisonNumberY = prisonLabelWord is null ? null : (double?)((prisonLabelWord.Top + prisonLabelWord.Bottom) / 2);
        var nameLabelWord = words.Where(word => (word.Normalized.StartsWith("name", StringComparison.Ordinal) ||
                                                 word.Normalized.StartsWith("narne", StringComparison.Ordinal) ||
                                                 word.Normalized.StartsWith("nane", StringComparison.Ordinal)) &&
                                                 word.Left < 0.20 && word.Top < 0.30)
            .OrderBy(word => word.Top).FirstOrDefault();
        var nameY = nameLabelWord is null ? null : (double?)((nameLabelWord.Top + nameLabelWord.Bottom) / 2);
        double? studentNameValueStartX = nameLabelWord is null ? null : nameLabelWord.Right + 0.002;
        var appliedWord = words.Where(word => word.Normalized.StartsWith("appli", StringComparison.Ordinal) && word.Left < 0.20 && word.Top is > 0.10 and < 0.30)
            .OrderBy(word => word.Top).FirstOrDefault();
        var courseWord = appliedWord is null ? null : words
            .Where(word => word.Normalized.StartsWith("course", StringComparison.Ordinal) && word.Left < 0.22 &&
                           Math.Abs((word.Top + word.Bottom) / 2 - (appliedWord.Top + appliedWord.Bottom) / 2) < 0.04)
            .OrderBy(word => Math.Abs(word.Left - appliedWord.Left)).FirstOrDefault();
        var leftCourseWord = words.Where(word => word.Normalized.StartsWith("course", StringComparison.Ordinal) &&
                                                  word.Left < 0.24 && word.Top is > 0.12 and < 0.34)
            .OrderBy(word => word.Top).FirstOrDefault();
        double? courseY = appliedWord is null
            ? leftCourseWord is null ? null : (double?)((leftCourseWord.Top + leftCourseWord.Bottom) / 2)
            : Math.Min(courseWord is null ? double.MaxValue : (courseWord.Top + courseWord.Bottom) / 2,
                (appliedWord.Top + appliedWord.Bottom) / 2);
        var courseAppliedValueStartX = new[] { appliedWord?.Right, courseWord?.Right, leftCourseWord?.Right }
            .Where(value => value is not null).Select(value => value!.Value).DefaultIfEmpty(double.NaN).Max();
        double? courseValueStart = double.IsNaN(courseAppliedValueStartX) ? null : courseAppliedValueStartX + 0.002;
        if (nameY is null && institutionY is { } institutionAnchor && courseY is { } courseAnchor && courseAnchor > institutionAnchor)
            nameY = (institutionAnchor + courseAnchor) / 2;
        if (institutionY is null && nameY is { } nameAnchor && courseY is { } courseAnchorForInstitution && courseAnchorForInstitution > nameAnchor)
            institutionY = nameAnchor - (courseAnchorForInstitution - nameAnchor);
        if (courseY is null && institutionY is { } institutionAnchorForCourse && nameY is { } nameAnchorForCourse && nameAnchorForCourse > institutionAnchorForCourse)
            courseY = nameAnchorForCourse + (nameAnchorForCourse - institutionAnchorForCourse);

        var subjectY = courseY is null ? null : FindY(word => word.Normalized.StartsWith("subject", StringComparison.Ordinal) &&
            word.Left < 0.20 && (word.Top + word.Bottom) / 2 > courseY && word.Top < 0.36);

        if (institutionY is null || nameY is null || courseY is null || subjectY is null ||
            institutionY >= nameY || nameY >= courseY || courseY >= subjectY)
            return SpatialFields.Empty with
            {
                InstitutionCenterY = institutionY,
                NameCenterY = nameY,
                CourseAppliedCenterY = courseY,
                PrisonNumberCenterY = prisonNumberY,
                CorrectionalUnitCenterY = correctionalUnitY,
                InstitutionValueStartX = institutionValueStartX,
                CorrectionalUnitValueStartX = correctionalUnitValueStartX,
                StudentNameValueStartX = studentNameValueStartX,
                PrisonNumberValueStartX = prisonNumberValueStartX,
                CourseAppliedValueStartX = courseValueStart
            };

        var firstBoundary = (institutionY.Value + nameY.Value) / 2;
        var secondBoundary = (nameY.Value + courseY.Value) / 2;
        var valuesEnd = Math.Max(courseY.Value, subjectY.Value - 0.004);

        string Region(double left, double right, double top, double bottom) => string.Join(" ", words
            .Where(word => word.Left >= left && word.Left < right && (word.Top + word.Bottom) / 2 >= top &&
                           (word.Top + word.Bottom) / 2 < bottom)
            .OrderBy(word => word.Top).ThenBy(word => word.Left)
            .Select(word => word.Text));

        const double leftValueStart = 0.20;
        const double leftValueEnd = 0.56;
        const double rightValueStart = 0.715;
        const double rightValueEnd = 0.93;
        return new SpatialFields(
            Region(leftValueStart, leftValueEnd, institutionY.Value - 0.025, firstBoundary),
            Region(rightValueStart, rightValueEnd, institutionY.Value - 0.025, firstBoundary),
            Region(leftValueStart, leftValueEnd, firstBoundary, secondBoundary),
            Region(rightValueStart, rightValueEnd, firstBoundary, secondBoundary),
            Region(leftValueStart, leftValueEnd, secondBoundary, valuesEnd),
            Region(rightValueStart, rightValueEnd, secondBoundary, valuesEnd),
            institutionY, nameY, courseY, prisonNumberY, correctionalUnitY,
            institutionValueStartX, correctionalUnitValueStartX, studentNameValueStartX,
            prisonNumberValueStartX, courseValueStart);
    }

    private static string NormalizeOcrToken(string value) => Regex.Replace(value ?? "", @"[^\p{L}\p{N}:]", "").ToLowerInvariant();

    private static string ExtractDocxText(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var body = document.MainDocumentPart?.Document.Body ?? throw new InvalidDataException("Word document has no body content.");
        return string.Join(Environment.NewLine, body.Descendants<Paragraph>()
            .Select(paragraph => string.Concat(paragraph.Descendants<Text>().Select(text => text.Text))));
    }

    private static List<List<PageText>> GroupForms(List<PageText> pages, int pagesPerForm)
    {
        if (pages.Count == 0) return [];
        if (pagesPerForm > 0) return pages.Chunk(pagesPerForm).Select(chunk => chunk.ToList()).ToList();
        var starts = pages.Select((page, index) => (page, index))
            .Where(item => IsFormStart(item.page.Text)).Select(item => item.index).ToList();
        // This template is two pages per student. If OCR sees most, but not all,
        // of the repeated front-page headings on a consistent page cadence, use
        // the document's page pairs so missed headings cannot merge adjacent forms.
        var expectedPairs = pages.Count / 2;
        if (pages.Count % 2 == 0 && expectedPairs > 0 &&
            starts.Count >= Math.Ceiling(expectedPairs * 0.70) &&
            starts.All(index => index % 2 == starts[0] % 2))
        {
            return pages.Chunk(2).Select(chunk => chunk.ToList()).ToList();
        }
        if (starts.Count == 0 || starts[0] != 0) starts.Insert(0, 0);
        return starts.Distinct().Order().Select((start, index) =>
        {
            var end = index + 1 < starts.Count ? starts[index + 1] : pages.Count;
            return pages.Skip(start).Take(end - start).ToList();
        }).Where(group => group.Count > 0).ToList();
    }

    private static bool IsFormStart(string text)
    {
        var value = Normalize(text).ToUpperInvariant();
        return value.Contains("ACCEPTANCE") && value.Contains("COURSE OFFERED") ||
               value.Contains("PRISON SCHOOL") && value.Contains("ACCEPTANCE");
    }

    private static StudentRecord ParseForm(IReadOnlyList<PageText> pages, string fileName, string sourcePath)
    {
        var front = pages[0].Text;
        var record = new StudentRecord
        {
            SourceFile = fileName,
            SourcePath = Path.GetFullPath(sourcePath),
            FirstPage = pages[0].PageNo,
            LastPage = pages[^1].PageNo,
            ExtractionMethod = string.Join(" + ", pages.Select(page => page.Method).Distinct()),
            Institution = GetHeaderField(pages[0], pages[0].InstitutionCell, spatial => spatial.Institution,
                "Institution", "Correctional Unit", 32, NormalizeInstitutionCode),
            CorrectionalUnit = GetHeaderField(pages[0], pages[0].CorrectionalUnitCell, spatial => spatial.CorrectionalUnit,
                "Correctional Unit", "Name", 48, NormalizeCorrectionalUnitCandidate),
            StudentName = GetHeaderField(pages[0], pages[0].StudentNameCell, spatial => spatial.StudentName,
                "Name", "Prison No.", 96, NormalizeStudentNameCandidate),
            PrisonNumber = GetPrisonNumberField(pages[0]),
            CourseApplied = GetHeaderField(pages[0], pages[0].CourseAppliedCell, spatial => spatial.CourseApplied, "Course Applied", "Course Offered by Prison School", 80),
            CourseOffered = NormalizeCourseOfferedCell(pages[0].CourseOfferedCell, offeredCell: true) is { Length: > 0 } cellCourse ? cellCourse :
                pages[0].SpatialFields is { } spatial
                    ? NormalizeCourseOfferedCell(spatial.CourseOffered, offeredCell: true) is { Length: > 0 } spatialCourse ? spatialCourse : GetCourseOffered(front)
                    : GetCourseOffered(front),
            SubjectChoices = GetSubjectChoices(pages[0].SubjectText, front,
                pages[0].Method is "PDF text" or "DOCX text"),
            SubjectConfidence = pages[0].SubjectConfidence,
            SubjectMinimumConfidence = pages[0].SubjectMinimumConfidence,
            SubjectRowConfidences = pages[0].SubjectRowConfidences ?? [],
            SubjectRowEvidenceBoxes = pages[0].SubjectRowEvidenceBoxes ?? [],
            AcceptScore = pages[0].AcceptScore,
            RejectScore = pages[0].RejectScore,
            DecisionEvidenceBox = pages[0].DecisionEvidenceBox ?? [],
            RecognitionModelVersion = pages[0].RecognitionModelVersion,
            GuideVersion = pages[0].GuideVersion,
            RequestsAppeals = GetField(front, "Request / Appeal(s)", "TO BE FILLED BY APPLICANT"),
            AcceptanceDecision = pages[0].RecognizedDecision is "Accept" or "Reject"
                ? pages[0].RecognizedDecision
                : GetDecision(front),
            WitnessName = GetField(front, "Name & Signature of Witnessing Officer", "Date"),
            ApplicantDate = GetDateAfter(front, "Signature of Applicant", "Name & Signature of Witnessing Officer"),
            WitnessDate = GetDateAfter(front, "Name & Signature of Witnessing Officer", "Please return this form")
        };
        if (record.StudentName.Trim().Length <= 3 || SameShortCode(record.StudentName, record.Institution)) record.StudentName = "";
        if (SameShortCode(record.PrisonNumber, record.Institution)) record.PrisonNumber = "";
        var recognizedSubject = record.SubjectChoices
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(choice => SubjectNormalizer.Normalize(choice) is not null);
        var coveredFields = new[]
        {
            !string.IsNullOrWhiteSpace(record.StudentName),
            !string.IsNullOrWhiteSpace(record.PrisonNumber),
            !string.IsNullOrWhiteSpace(record.CorrectionalUnit),
            !string.IsNullOrWhiteSpace(record.CourseApplied),
            NormalizeCourseOffered(record.CourseOffered).Length > 0,
            recognizedSubject,
            record.AcceptanceDecision is "Accept" or "Reject"
        }.Count(covered => covered);
        record.Confidence = coveredFields / 7.0;
        record.ReviewStatus = ReviewStatusEvaluator.Evaluate(record);
        return record;
    }

    private static bool SameShortCode(string left, string right)
    {
        var a = Regex.Replace(left ?? "", @"[^A-Za-z0-9]", "").ToUpperInvariant();
        var b = Regex.Replace(right ?? "", @"[^A-Za-z0-9]", "").ToUpperInvariant();
        if (a.Length is 0 or > 8 || b.Length is 0 or > 8) return false;
        static string NormalizeCode(string value) => value.Replace('I', '1').Replace('L', '1').Replace('O', '0');
        return NormalizeCode(a) == NormalizeCode(b);
    }

    private static string GetDateAfter(string text, string anchor, string endAnchor)
    {
        var anchorIndex = text.IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
        if (anchorIndex < 0) return "";
        var dateIndex = text.IndexOf("Date", anchorIndex + anchor.Length, StringComparison.OrdinalIgnoreCase);
        if (dateIndex < 0) return "";
        var valueStart = dateIndex + "Date".Length;
        var endIndex = text.IndexOf(endAnchor, valueStart, StringComparison.OrdinalIgnoreCase);
        var value = endIndex >= 0 ? text[valueStart..endIndex] : text[valueStart..];
        value = Normalize(value).Trim(' ', ':', '.', '-', '_');
        return value.Length > 80 ? value[..80].Trim() : value;
    }

    private static string GetField(string text, string label, string nextLabel)
    {
        var start = LabelPattern(label);
        var end = LabelPattern(nextLabel);
        var match = Regex.Match(text, $@"(?is)(?:^|\b){start}\s*:?\s*(?<value>.*?)(?=\s*(?:{end})(?!\w)|$)");
        if (!match.Success) return "";
        var value = Normalize(match.Groups["value"].Value).Trim(' ', ':', '.', '-', '–', '_');
        if (Regex.IsMatch(value, @"(?i)^(see reverse for guide|please return this form to prison school)$")) return "";
        return value.Length > 240 ? value[..240].Trim() : value;
    }

    private static string GetField(PageText page, Func<SpatialFields, string> spatialSelector, string label, string nextLabel)
    {
        // Spatial parsing is deliberately conservative and can return an empty
        // value when a printed anchor is missed. Keep its value when available,
        // but fall back to the recognized page text for this field when it is
        // blank; otherwise one missed anchor suppresses every typed field.
        var spatialValue = page.SpatialFields is { } spatial
            ? spatialSelector(spatial)
            : "";
        return !string.IsNullOrWhiteSpace(spatialValue)
            ? spatialValue
            : GetField(page.Text, label, nextLabel);
    }

    private static string GetHeaderField(PageText page, string cellValue, Func<SpatialFields, string> spatialSelector,
        string label, string nextLabel, int maxLength, Func<string, string>? normalizeCandidate = null)
    {
        var candidates = new List<string> { cellValue };
        if (page.SpatialFields is { } spatial) candidates.Add(spatialSelector(spatial));
        candidates.Add(GetField(page.Text, label, nextLabel));
        foreach (var candidate in candidates.SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
        {
            var normalized = normalizeCandidate?.Invoke(candidate) ?? NormalizeHeaderCell(candidate, maxLength);
            if (normalized.Length > 0 && normalized.Length <= maxLength) return normalized;
        }
        return "";
    }

    private static string NormalizeStudentNameCandidate(string value)
    {
        var name = NormalizeHeaderCell(value, 96);
        if (name.Length <= 3) return "";
        if (Regex.IsMatch(name, @"(?i)^[A-Z]{1,3}\d{1,2}$") ||
            Regex.IsMatch(name, @"^[A-Z]?\d{7,12}[A-Z]?$")) return "";
        return name;
    }

    private static string NormalizeCorrectionalUnitCandidate(string value)
    {
        var unit = NormalizeHeaderCell(value, 48).ToUpperInvariant();
        unit = Regex.Replace(unit, @"^(?:CORRECTIONAL\s+)?UNIT\s*:?\s*", "");
        unit = Regex.Replace(unit, @"^T\s+(?=[A-Z]{2,10}$)", "");
        unit = Regex.Replace(unit, @"[\u2010-\u2015\u2212_/]", "-");
        unit = Regex.Replace(unit, @"\s*[-]\s*", "-");
        unit = Regex.Replace(unit, @"\s+", "");
        if (Regex.IsMatch(unit, @"^(?:[A-Z]{2,10}|[A-Z]?\d{1,3}(?:-\d{1,3}){0,4}|[A-Z]{1,4}\d{1,3}(?:-\d{1,3}){0,3})$"))
            return unit;
        return "";
    }

    private static string GetPrisonNumberField(PageText page)
    {
        // Check independent OCR views in order. A partial crop must not mask a
        // complete page-level reading; invalid fragments are left blank for review.
        var candidates = page.PrisonNumberCell.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (page.SpatialFields is { } spatial) candidates.Add(spatial.PrisonNumber);
        candidates.Add(GetField(page.Text, "Prison No.", "Course Applied"));
        var validCandidates = candidates.Select(NormalizePrisonNumberCandidate)
            .Where(value => value.Length > 0).GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ToArray();
        if (validCandidates.Length == 0) return "";
        if (validCandidates.Length > 1 && validCandidates[0].Count() == validCandidates[1].Count()) return "";
        return validCandidates[0].Key;
    }

    private static string NormalizePrisonNumberCandidate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.ToUpperInvariant();
        text = Regex.Replace(text, @"\bPRISON\s*NO\.?\s*:?[\s]*", " ");
        text = Regex.Replace(text, @"\bNO\.?\s*:?\s*", " ");
        foreach (Match match in Regex.Matches(text, @"[A-Z0-9]{9,12}"))
        {
            var token = match.Value;
            if (!Regex.IsMatch(token, @"^[A-Z][0-9OQI]{9}[A-Z]?$")) continue;
            var prefix = token[..1];
            var suffix = char.IsLetter(token[^1]) ? token[^1].ToString() : "";
            var digitEnd = suffix.Length == 0 ? token.Length : token.Length - 1;
            var digits = token[1..digitEnd].Replace('O', '0').Replace('Q', '0').Replace('I', '1');
            if (!Regex.IsMatch(digits, @"^\d{9}$")) continue;
            return prefix + digits + suffix;
        }
        return "";
    }

    private static string GetCourseOffered(string text)
    {
        var value = GetField(text, "Course Offered by Prison School", "Subject Choices");
        var offeredCode = NormalizeCourseOffered(value);
        if (offeredCode.Length > 0) return offeredCode;
        if (Regex.IsMatch(value, @"(?i)^\s*LEVEL\s*$")) return "A LEVEL";

        // Scanned copies often split or partially lose this printed label. Limit
        // fallback to the text between Course Applied and Subject Choices, then
        // take the last G1/G2/G3 token so Course Applied is not mistaken for it.
        var section = GetField(text, "Course Applied", "Subject Choices");
        offeredCode = NormalizeCourseOffered(section);
        if (offeredCode.Length > 0)
        {
            var levels = Regex.Matches(section, @"(?i)\bG\s*([123])\b");
            if (offeredCode == "A LEVEL" || levels.Count >= 2) return offeredCode;
        }
        var candidates = Regex.Matches(section, @"(?i)\bG\s*([123])\b");
        if (candidates.Count >= 2) return "G" + candidates[^1].Groups[1].Value;

        // OCR may miss the table labels entirely. The applied course and offered
        // course are in that order on the form; use the second code only when both
        // are present, and leave a single ambiguous code for human review.
        candidates = Regex.Matches(text, @"(?i)\bG\s*([123])\b");
        return candidates.Count >= 2 ? "G" + candidates[^1].Groups[1].Value : "";
    }

    private static string NormalizeCourseOffered(string value)
    {
        if (Regex.IsMatch(value ?? "", @"(?i)\bA\s*[- ]?\s*LEVEL\b")) return "A LEVEL";
        var offered = Regex.Match(value ?? "", @"(?i)\bG\s*([123])\b");
        return offered.Success ? "G" + offered.Groups[1].Value : "";
    }

    private static string NormalizeCourseOfferedCell(string value, bool offeredCell = false)
    {
        var normalized = NormalizeCourseOffered(value);
        if (normalized.Length > 0) return normalized;
        var courseCellContext = offeredCell || Regex.IsMatch(value ?? "", @"(?i)course\s+offered|prison\s+school|\boffered\b");
        if (courseCellContext)
        {
            // In this fixed printed cell, OCR often mistakes the letter G for 6
            // (for example, "G2" becomes "62"). Do not apply this to general
            // page text, where a bare number could be unrelated data.
            var confusedLevel = Regex.Match(value ?? "", @"(?i)(?<![\p{L}\p{N}])6\s*([123])(?!\d)");
            if (confusedLevel.Success) return "G" + confusedLevel.Groups[1].Value;
        }
        var hasLevel = Regex.IsMatch(value ?? "", @"(?i)\bLEVEL\b");
        var hasGLevel = Regex.IsMatch(value ?? "", @"(?i)\bG\s*[123]\b");
        var hasOfferLabel = courseCellContext;
        return hasLevel && !hasGLevel && (offeredCell || hasOfferLabel) ? "A LEVEL" : "";
    }

    private static string LabelPattern(string label) => string.Join(@"\s+", label.Split(' ').Select(Regex.Escape));

    private static string GetSubjectChoices(string subjectCropText, string front, bool allowEmbeddedTextFallback)
    {
        if (!string.IsNullOrWhiteSpace(subjectCropText)) return subjectCropText;
        if (!allowEmbeddedTextFallback) return "";
        var section = GetField(front, "Subject Choices", "Request / Appeal(s)");
        section = Regex.Replace(section, @"(?i)see reverse for guide", "");
        var selections = new List<string>();
        foreach (Match match in Regex.Matches(section,
                     @"(?:^|\s)(?<n>[1-6])\s*[:.)-]?\s*(?<v>[^\d]{2,80}?)(?=(?:\s+[1-6]\s*[:.)-]?)|$)"))
        {
            var choice = Normalize(match.Groups["v"].Value).Trim(' ', ':', '-', '.', '–');
            if (choice.Length > 1 && !Regex.IsMatch(choice, @"(?i)^(subject choices|request|appeal)$"))
                selections.Add($"{match.Groups["n"].Value}: {choice}");
        }
        return string.Join("; ", selections.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string GetDecision(string text)
    {
        var match = Regex.Match(text, @"(?is)I\s*([☒☑✓✔xX])\s*(accept|reject)|\[(?<check>[xX✓✔])\]\s*(?<word>accept|reject)");
        if (!match.Success) return "Needs review";
        var word = match.Groups["word"].Success ? match.Groups["word"].Value : match.Groups[2].Value;
        return word.Equals("accept", StringComparison.OrdinalIgnoreCase) ? "Accept" : "Reject";
    }

    private static string Normalize(string value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
    private sealed record PageText(int PageNo, string Text, string Method, string SubjectText = "", double SubjectConfidence = 0,
        double SubjectMinimumConfidence = 0, SpatialFields? SpatialFields = null, string RecognizedDecision = "", string CourseOfferedCell = "",
        double AcceptScore = 0, double RejectScore = 0, Dictionary<int, double>? SubjectRowConfidences = null,
        Dictionary<int, int[]>? SubjectRowEvidenceBoxes = null, int[]? DecisionEvidenceBox = null,
        string RecognitionModelVersion = "", string GuideVersion = "unresolved", string InstitutionCell = "", string CorrectionalUnitCell = "",
        string StudentNameCell = "", string PrisonNumberCell = "", string CourseAppliedCell = "");
    private sealed record RecognizedPage(string Text, SpatialFields Fields);
    private sealed record PrintedIdentityCells(string Institution, string CorrectionalUnit, string StudentName,
        string PrisonNumber, string CourseApplied);
    private sealed record OcrToken(string Text, string Normalized, double Left, double Top, double Right, double Bottom, int LineIndex);
    private sealed record SpatialFields(string Institution, string CorrectionalUnit, string StudentName,
        string PrisonNumber, string CourseApplied, string CourseOffered,
        double? InstitutionCenterY = null, double? NameCenterY = null, double? CourseAppliedCenterY = null,
        double? PrisonNumberCenterY = null, double? CorrectionalUnitCenterY = null,
        double? InstitutionValueStartX = null, double? CorrectionalUnitValueStartX = null,
        double? StudentNameValueStartX = null, double? PrisonNumberValueStartX = null,
        double? CourseAppliedValueStartX = null)
    {
        public static SpatialFields Empty { get; } = new("", "", "", "", "", "");
    }
}
