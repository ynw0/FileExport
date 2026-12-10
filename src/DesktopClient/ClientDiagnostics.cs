using System.IO;
using System.Text;

namespace FileExport.DesktopClient;

internal static class ClientDiagnostics
{
    private static readonly object Gate = new();
    internal static string DirectoryPath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileExport", "Logs");
    internal static void Write(string eventName, string detail = "")
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                string path = Path.Combine(DirectoryPath, $"{DateTime.Now:yyyy-MM-dd}-{Environment.ProcessId}.log");
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {eventName} {detail}".Replace('\r',' ').Replace('\n',' ') + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
