using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TaskbarInfo;

/// <summary>点了一格之后：做完了；做完了但没有状态可看（场景、按钮）；还没做，要再点一下。</summary>
public enum Pressed { Done, Sent, Confirm }

/// <summary>一种可以显示的信息。Read 在后台线程调用，允许慢；返回 null 表示暂时读不到。</summary>
/// <param name="Seconds">刷新间隔。</param>
/// <param name="External">会访问外部网络。只有勾选后才读，设置窗口不会替它预读数值。</param>
/// <param name="Sample">还不知道数值时，按这么长估算宽度。</param>
/// <param name="Click">点这一格时做的事，也在后台线程调用，参数是有没有确认过；做不成就抛异常。null 表示只能看。</param>
public sealed record Metric(string Id, string Group, string Name, int Seconds, Func<Task<string?>> Read, string Detail = "", bool External = false, string Sample = "—", Func<bool, Task<Pressed>>? Click = null);

public static class Metrics
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    static Metric M(string id, string group, string name, Func<string?> read, int seconds = 2, string detail = "") =>
        new(id, group, name, seconds, () => Task.FromResult(read()), detail);

    static readonly Metric[] Fixed =
    [
        M("@cpu_temp", "CPU", "CPU 温度", () => Temp(HostSensors.CpuPackage("Temperature"))),
        M("@cpu_power", "CPU", "CPU 功耗", () => Watt(HostSensors.CpuPackage("Power"))),
        M("@cpu_load", "CPU", "CPU 占用", () => Percent(Perf.Read().CpuLoad)),
        M("@cpu_clock", "CPU", "CPU 频率", () => Ghz(Perf.Read().CpuMhz)),

        M("@gpu_temp", "显卡", "显卡温度", () => Temp(Gpu.Read()?.Temp)),
        M("@gpu_power", "显卡", "显卡功耗", () => Watt(Gpu.Read()?.Power)),
        M("@gpu_load", "显卡", "显卡占用", () => Percent(Gpu.Read()?.Load)),
        M("@gpu_mem", "显卡", "显存已用", () => Size(Gpu.Read()?.MemUsed)),
        M("@gpu_mem_load", "显卡", "显存占用", () => Gpu.Read() is { MemTotal: > 0 } g ? Percent(100.0 * g.MemUsed / g.MemTotal) : null),
        M("@gpu_clock", "显卡", "显卡频率", () => Mhz(Gpu.Read()?.Clock)),
        M("@gpu_mem_clock", "显卡", "显存频率", () => Mhz(Gpu.Read()?.MemClock)),
        M("@gpu_fan", "显卡", "显卡风扇", () => Percent(Gpu.Read()?.Fan)),

        M("@mem_load", "内存", "内存占用", () => Percent(Memory.Read().Load)),
        M("@mem_used", "内存", "内存已用", () => Size(Memory.Read().Used)),
        M("@mem_free", "内存", "内存可用", () => Size(Memory.Read().Free)),
        M("@mem_commit", "内存", "虚拟内存", () => Percent(Memory.Read().Commit)),

        M("@net_down", "网络", "下载", () => Rate(Network.Read().InRate)),
        M("@net_up", "网络", "上传", () => Rate(Network.Read().OutRate)),
        M("@net_down_total", "网络", "开机后下载", () => Size(Network.Read().In), 10),
        M("@net_up_total", "网络", "开机后上传", () => Size(Network.Read().Out), 10),
        M("@ip_local", "网络", "本机 IP", LocalIp, 30),
        new("@ping_gateway", "网络", "网关延迟", 5, () => PingAsync(Gateway())),
        new("@ping_internet", "网络", "外网延迟", 5, () => PingAsync("1.1.1.1"), "每 5 秒 ping 1.1.1.1", true, "999 ms"),
        new("@ip_public", "网络", "公网 IP", 600, async () => (await Http.GetStringAsync("https://api.ipify.org")).Trim(), "每 10 分钟访问 api.ipify.org", true, "255.255.255.255"),

        M("@disk_read", "硬盘", "硬盘读取", () => Rate(Perf.Read().DiskRead)),
        M("@disk_write", "硬盘", "硬盘写入", () => Rate(Perf.Read().DiskWrite)),
        M("@disk_load", "硬盘", "硬盘活动", () => Percent(Perf.Read().DiskLoad)),

        M("@clock", "时间", "时间", () => DateTime.Now.ToString("HH:mm:ss"), 1),
        M("@date", "时间", "日期", () => DateTime.Now.ToString("M月d日 ddd", CultureInfo.GetCultureInfo("zh-CN")), 1),
        M("@uptime", "时间", "已开机", () => Uptime(TimeSpan.FromMilliseconds(Environment.TickCount64)), 30),
        Zone("beijing", "北京时间", "China Standard Time"),
        Zone("tokyo", "东京时间", "Tokyo Standard Time"),
        Zone("london", "伦敦时间", "GMT Standard Time"),
        Zone("newyork", "纽约时间", "Eastern Standard Time"),
        Zone("losangeles", "洛杉矶时间", "Pacific Standard Time"),
        Zone("utc", "UTC", "UTC"),

        M("@volume", "系统", "音量", () => Audio.Read(output: true), 1),
        M("@mic", "系统", "麦克风", () => Audio.Read(output: false), 1),
        new("@media", "系统", "正在播放", 2, Desktop.NowPlaying),
        M("@capslock", "系统", "大写锁定", () => Console.CapsLock ? "开" : "关", 1),
        M("@recycle_bin", "系统", "回收站", () => Size(Desktop.RecycleBinBytes()), 60),

        .. Switches.All,
    ];

    static readonly Dictionary<string, Metric> ById = Fixed.ToDictionary(m => m.Id);

    /// <summary>这台电脑上所有可选的本机信息。要枚举设备，放后台线程调用。</summary>
    public static List<Metric> Catalog() =>
    [
        .. Fixed,
        .. Safe(() => DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed).Select(d => DriveFree(d.Name[..1]))),
        .. Safe(() => DiskTemperature.List().Select(d => DiskTemp(d.Id, $"硬盘 {d.Index} 温度", d.Name))),
        .. Safe(() => Bluetooth.List().Select(b => BluetoothBattery(b.Id, b.Name))),
        .. HostSensors.Latest.Values.Select(s => HostSensor(s.Id, s.Name, s.Hardware)),
    ];

    /// <summary>某一类设备枚举失败时只少这一类，不影响其他项目。</summary>
    static List<Metric> Safe(Func<IEnumerable<Metric>> list)
    {
        try { return [.. list()]; }
        catch (Exception) { return []; }
    }

    /// <summary>由保存的 Id 还原；不认识的 @ 项（例如换了硬件）一直显示“—”，其余当作 Home Assistant 实体。</summary>
    public static Metric Create(string id, Config config)
    {
        if (ById.TryGetValue(id, out var known)) return known;
        string Rest(string prefix) => id[prefix.Length..];
        if (id.StartsWith("@drive:")) return DriveFree(Rest("@drive:"));
        if (id.StartsWith("@disktemp:")) return DiskTemp(Rest("@disktemp:"), "", "");
        if (id.StartsWith("@bt:")) return BluetoothBattery(Rest("@bt:"), "");
        if (id.StartsWith("@hw:")) return HostSensor(Rest("@hw:"), "", "");
        if (id.StartsWith('@')) return M(id, "", id, () => null, 60);
        return new(id, "Home Assistant", id, 10, async () => config.HaUrl == "" || config.GetToken() is not { Length: > 0 } token
            ? null : (await HomeAssistant.GetAsync(config.HaUrl, token, id)).Display,
            Click: HomeAssistant.CanPress(id) ? confirmed => HomeAssistant.PressAsync(config.HaUrl, config.GetToken(), id, confirmed) : null);
    }

    static Metric DriveFree(string letter) => M("@drive:" + letter, "硬盘", $"{letter} 盘剩余",
        () => new DriveInfo(letter) is { IsReady: true } d ? Size(d.AvailableFreeSpace) : null, 60);

    static Metric DiskTemp(string id, string name, string model) =>
        M("@disktemp:" + id, "硬盘", name, () => Temp(DiskTemperature.Read(id)), 10, model);

    static Metric BluetoothBattery(string id, string name) =>
        M("@bt:" + id, "蓝牙电量", name, () => Percent(Bluetooth.Battery(id)), 60, "连接后显示");

    static Metric HostSensor(string id, string name, string hardware) => M("@hw:" + id, "传感器", name, () =>
        HostSensors.Latest.TryGetValue(id, out var s) ? s.Type switch
        {
            "Temperature" => Temp(s.Value),
            "Power" => Watt(s.Value),
            "Fan" => s.Value is { } v ? $"{v:0} 转" : null,
            "Voltage" => s.Value is { } v ? $"{v:0.00} V" : null,
            _ => null,
        } : null, 2, hardware);

    static Metric Zone(string id, string name, string zone) => M("@time_" + id, "时间", name,
        () => TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, zone).ToString("HH:mm"), 1);

    static string? LocalIp()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
        socket.Connect("1.1.1.1", 53); // UDP 的 Connect 只查路由，不发包
        return (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString();
    }

    static string? Gateway() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().GatewayAddresses)
        .Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(System.Net.IPAddress.Any))?.ToString();

    static async Task<string?> PingAsync(string? host)
    {
        if (host is null) return null;
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, 2000);
        return reply.Status == IPStatus.Success ? $"{reply.RoundtripTime} ms" : "超时";
    }

    // ---- 格式 ----

    static string? Temp(double? v) => v is { } x ? $"{x:0}°C" : null;
    static string? Watt(double? v) => v is { } x ? $"{x:0} W" : null;
    static string? Percent(double? v) => v is { } x ? $"{x:0}%" : null;
    static string? Mhz(double? v) => v is { } x ? $"{x:0} MHz" : null;
    static string? Ghz(double? mhz) => mhz is { } x ? $"{x / 1000:0.0} GHz" : null;

    public static string? Rate(double? bytesPerSecond) => bytesPerSecond is { } b
        ? b < 1024 * 1000 ? $"{b / 1024:0} KB/s" : b < 1024 * 1024 * 100 ? $"{b / 1048576:0.0} MB/s" : $"{b / 1048576:0} MB/s"
        : null;

    public static string? Size(double? bytes) => bytes switch
    {
        null => null,
        < 1048576000 => $"{bytes / 1048576:0} MB",
        < 107374182400 => $"{bytes / 1073741824:0.0} GB",
        < 1073741824000 => $"{bytes / 1073741824:0} GB",
        _ => $"{bytes / 1099511627776:0.0} TB",
    };

    public static string Uptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}天{t.Hours}时" : t.TotalHours >= 1 ? $"{t.Hours}时{t.Minutes}分" : $"{t.Minutes}分";
}
