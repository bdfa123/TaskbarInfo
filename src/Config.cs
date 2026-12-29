using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskbarInfo;

/// <summary>任务栏上的一格。Id 是内置项（@ 开头）或 Home Assistant 的 entity_id。</summary>
public sealed class Item
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>显示在任务栏图标右边（靠近托盘），否则在左边。</summary>
    public bool Right { get; set; }
}

/// <summary>整体统一的字体外观。空字符串表示默认。</summary>
public sealed record Look
{
    public string Font { get; init; } = "";
    public double LabelSize { get; init; } = 11;
    public double ValueSize { get; init; } = 13;
    public int ValueWeight { get; init; } = 600;
    /// <summary>#RRGGBB；空 = 跟随任务栏深浅色。</summary>
    public string LabelColor { get; init; } = "";
    public string ValueColor { get; init; } = "";
}

public sealed class Config
{
    public string HaUrl { get; set; } = "";
    /// <summary>长期访问令牌，用 Windows DPAPI 加密，只有当前 Windows 用户能解开。</summary>
    public string HaTokenEncrypted { get; set; } = "";
    public List<Item> Items { get; set; } = [];
    public Look Look { get; set; } = new();

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>测试会改到临时目录，避免写到用户真正的配置。</summary>
    public static string DefaultPath { get; internal set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarInfo", "config.json");

    public static Config Load(string? path = null)
    {
        path ??= DefaultPath;
        if (File.Exists(path))
        {
            try { return JsonSerializer.Deserialize<Config>(File.ReadAllText(path)) ?? Default(); }
            catch (JsonException) { File.Copy(path, path + ".bad", overwrite: true); }
        }
        return Default();
    }

    static Config Default() =>
        new()
        {
            Items =
            [
                new() { Id = "@cpu_temp", Label = "CPU 温度" }, new() { Id = "@cpu_power", Label = "CPU 功耗" },
                new() { Id = "@gpu_temp", Label = "显卡温度" }, new() { Id = "@gpu_power", Label = "显卡功耗" },
            ],
        };

    /// <summary>文件可能正被杀毒、同步之类的程序占着，隔 0.1 秒再试；还是不行就返回 false。</summary>
    public bool Save(string? path = null, int tries = 5)
    {
        path ??= DefaultPath;
        for (; ; Thread.Sleep(100))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
                File.Move(path + ".tmp", path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (--tries <= 0) return false; }
        }
    }

    public string GetToken()
    {
        if (HaTokenEncrypted == "") return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(HaTokenEncrypted), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }

    public void SetToken(string token) => HaTokenEncrypted = token == "" ? "" : Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
}
