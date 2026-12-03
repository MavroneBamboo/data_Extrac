using System.Text;

namespace AcceptanceFormExtractor.Services;

public sealed class DiagnosticLog
{
    private readonly object _gate = new();
    private readonly string _path;
    public DiagnosticLog()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "Logs");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, $"Extractor_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        Write("Started. Diagnostic log intentionally excludes form contents and source file paths.");
        Write($"OS: {Environment.OSVersion.Version}; app: {typeof(DiagnosticLog).Assembly.GetName().Version}.");
    }
    public void Write(string message) { lock (_gate) File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}", Encoding.UTF8); }
    public void Export(string targetPath) { lock (_gate) File.Copy(_path, targetPath, true); }
}
