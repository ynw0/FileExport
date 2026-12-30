using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FileExport.DesktopClient;

// 客户端本机设置：关闭行为和开机自启。
internal sealed class ClientPreferences
{
    internal bool CloseToTray { get; set; }
    internal bool AutoStart { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileExport", "client-settings.json");

    internal static ClientPreferences Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ClientPreferences>(File.ReadAllText(FilePath)) ?? new ClientPreferences();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            ClientDiagnostics.Write("读取客户端设置失败", error.GetType().Name);
        }
        return new ClientPreferences();
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        ApplyAutoStart();
    }

    // 开机自启写入当前用户启动项，指向已安装的客户端程序。
    private void ApplyAutoStart()
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (AutoStart && Environment.ProcessPath is { Length: > 0 } path)
            key.SetValue("FileExport", $"\"{path}\"");
        else
            key.DeleteValue("FileExport", false);
    }
}
