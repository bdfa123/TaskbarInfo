using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Windows.Devices.Enumeration;
using Windows.Media.Control;

namespace TaskbarInfo;

/// <summary>多个项目共用一次采样：0.9 秒内的重复读取直接返回上次结果。</summary>
sealed class Shared<T>(Func<T> sample)
{
    readonly Lock _lock = new();
    long _at = long.MinValue / 2;
    T _value = default!;

    public T Get()
    {
        lock (_lock)
        {
            if (Environment.TickCount64 - _at < 900) return _value;
            _value = sample();
            _at = Environment.TickCount64;
            return _value;
        }
    }
}

sealed record PerfReading(double? CpuLoad, double? CpuMhz, double? DiskRead, double? DiskWrite, double? DiskLoad);

/// <summary>Windows 性能计数器，和任务管理器同一来源。</summary>
static class Perf
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out CounterValue value);
    [StructLayout(LayoutKind.Sequential)] struct CounterValue { public uint Status; public double Value; }
    const uint DoubleNoCap = 0x200 | 0x8000;

    static nint _query;
    static nint[] _counters = [];
    static readonly double BaseMhz = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", 0) is int mhz ? mhz : 0;
    static readonly Shared<PerfReading> Sample = new(Collect);
    public static PerfReading Read() => Sample.Get();

    static PerfReading Collect()
    {
        if (_query == 0)
        {
            PdhOpenQueryW(null, 0, out _query);
            _counters = [.. new[]
            {
                @"\Processor Information(_Total)\% Processor Utility",
                @"\Processor Information(_Total)\% Processor Performance",
                @"\PhysicalDisk(_Total)\Disk Read Bytes/sec",
                @"\PhysicalDisk(_Total)\Disk Write Bytes/sec",
                @"\PhysicalDisk(_Total)\% Idle Time",
            }.Select(path => { PdhAddEnglishCounterW(_query, path, 0, out var c); return c; })];
        }
        PdhCollectQueryData(_query);
        // 速率类计数器要两次采样才有值，第一次为 null
        var v = _counters.Select(c => PdhGetFormattedCounterValue(c, DoubleNoCap, out _, out var x) == 0 && x.Status <= 1 ? x.Value : (double?)null).ToArray();
        return new(v[0] is { } load ? Math.Min(load, 100) : null, v[1] * BaseMhz / 100, v[2], v[3], v[4] is { } idle ? Math.Clamp(100 - idle, 0, 100) : null);
    }
}

sealed record MemoryReading(double Load, double Used, double Free, double Commit);

static class Memory
{
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Status status);
    [StructLayout(LayoutKind.Sequential)]
    struct Status { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }

    public static MemoryReading Read()
    {
        var s = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        GlobalMemoryStatusEx(ref s);
        return new(s.Load, s.TotalPhys - s.AvailPhys, s.AvailPhys, 100.0 * (s.TotalPage - s.AvailPage) / Math.Max(1, s.TotalPage));
    }
}

sealed record NetReading(double In, double Out, double? InRate, double? OutRate);

/// <summary>只统计物理网卡，避免把 VPN、WSL、代理等虚拟网卡的同一份流量重复算进去。</summary>
static class Network
{
    [DllImport("iphlpapi.dll")] static extern int GetIfTable2(out nint table);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(nint table);

    static (double In, double Out, long At)? _last;
    static readonly Shared<NetReading> Sample = new(Collect);
    public static NetReading Read() => Sample.Get();

    static NetReading Collect()
    {
        // MIB_IF_TABLE2：4 字节行数 + 4 字节对齐，之后每行 MIB_IF_ROW2 共 1352 字节
        const int RowSize = 1352, FlagsAt = 1152, StatusAt = 1156, InAt = 1208, OutAt = 1280;
        double received = 0, sent = 0;
        if (GetIfTable2(out var table) != 0) return new(0, 0, null, null);
        try
        {
            for (int i = 0, rows = Marshal.ReadInt32(table); i < rows; i++)
            {
                var row = table + 8 + i * RowSize;
                var flags = Marshal.ReadByte(row, FlagsAt);
                var hardware = (flags & 1) != 0 && (flags & 2) == 0; // 第 0 位：物理网卡；第 1 位：过滤驱动的影子接口
                if (!hardware || Marshal.ReadInt32(row, StatusAt) != 1) continue;
                received += Marshal.ReadInt64(row, InAt);
                sent += Marshal.ReadInt64(row, OutAt);
            }
        }
        finally { FreeMibTable(table); }

        var now = Environment.TickCount64;
        double? inRate = null, outRate = null;
        if (_last is { } last && now > last.At)
        {
            var seconds = (now - last.At) / 1000.0;
            inRate = Math.Max(0, received - last.In) / seconds; // 网卡断开重连后计数会变小
            outRate = Math.Max(0, sent - last.Out) / seconds;
        }
        _last = (received, sent, now);
        return new(received, sent, inRate, outRate);
    }
}

sealed record GpuReading(double? Temp, double? Power, double? Load, double? MemUsed, double? MemTotal, double? Clock, double? MemClock, double? Fan);

/// <summary>NVIDIA 驱动自带的 NVML，不需要管理员权限。只读第一块卡。</summary>
static class Gpu
{
    const string Dll = "nvml.dll";
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlInit_v2();
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlShutdown();
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetTemperature(nint device, int sensor, out uint celsius);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization rates);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetMemoryInfo(nint device, out MemoryInfo info);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetClockInfo(nint device, int clock, out uint mhz);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetFanSpeed(nint device, out uint percent);
    [StructLayout(LayoutKind.Sequential)] struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] struct MemoryInfo { public ulong Total, Free, Used; }

    static nint _device;
    static readonly Shared<GpuReading?> Sample = new(Collect);
    public static GpuReading? Read() => Sample.Get();

    static GpuReading? Collect()
    {
        try
        {
            if (_device == 0)
            {
                if (nvmlInit_v2() != 0) return null;
                if (nvmlDeviceGetHandleByIndex_v2(0, out _device) != 0) { _device = 0; nvmlShutdown(); return null; }
            }
            var d = _device;
            double? temp = nvmlDeviceGetTemperature(d, 0, out var t) == 0 ? t : null;
            double? power = nvmlDeviceGetPowerUsage(d, out var mw) == 0 ? mw / 1000.0 : null;
            // 句柄失效（如驱动重置）时下次重新初始化
            if (temp is null && power is null) { nvmlShutdown(); _device = 0; return null; }
            var hasMemory = nvmlDeviceGetMemoryInfo(d, out var m) == 0;
            return new(temp, power,
                nvmlDeviceGetUtilizationRates(d, out var u) == 0 ? u.Gpu : null,
                hasMemory ? m.Used : null, hasMemory ? m.Total : null,
                nvmlDeviceGetClockInfo(d, 0, out var clock) == 0 ? clock : null,
                nvmlDeviceGetClockInfo(d, 2, out var memClock) == 0 ? memClock : null,
                nvmlDeviceGetFanSpeed(d, out var fan) == 0 ? fan : null);
        }
        catch (DllNotFoundException) { return null; }
    }
}

/// <summary>硬盘温度，走 Windows 存储查询接口，不需要管理员权限；部分机械硬盘不支持。</summary>
static class DiskTemperature
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);

    static byte[]? Query(int disk, int property)
    {
        using var handle = CreateFileW($@"\\.\PhysicalDrive{disk}", 0, 3, 0, 3, 0, 0);
        if (handle.IsInvalid) return null;
        var input = new byte[12];
        BitConverter.TryWriteBytes(input, property);
        var output = new byte[1024];
        return DeviceIoControl(handle, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, input, input.Length, output, output.Length, out var n, 0) ? output[..n] : null;
    }

    static double? Celsius(int disk)
    {
        // STORAGE_TEMPERATURE_DATA_DESCRIPTOR：12 处是传感器数量，24 起每个 16 字节，其中 +2 是摄氏度
        var data = Query(disk, 52);
        if (data is null || data.Length < 28 || BitConverter.ToUInt16(data, 12) == 0) return null;
        var celsius = BitConverter.ToInt16(data, 26);
        return celsius is > 0 and < 150 ? celsius : null;
    }

    /// <summary>Id 是序列号：Windows 的磁盘编号在增减硬盘或重启后可能会变。</summary>
    public static double? Read(string id) => List().FirstOrDefault(d => d.Id == id).Celsius;

    public static IEnumerable<(string Id, int Index, string Name, double? Celsius)> List()
    {
        for (var i = 0; i < 32; i++)
        {
            if (Celsius(i) is not { } celsius) continue;
            var device = Query(i, 0); // STORAGE_DEVICE_DESCRIPTOR：16 处是型号字符串的偏移，24 处是序列号的
            var name = Text(device, 16) ?? $"硬盘 {i}";
            yield return (Text(device, 24) ?? name, i, name, celsius);
        }

        static string? Text(byte[]? d, int field)
        {
            var at = d is not null && d.Length >= field + 4 ? BitConverter.ToInt32(d, field) : 0;
            var end = at > 0 && at < d!.Length ? Array.IndexOf(d, (byte)0, at) : -1;
            return end > at && Encoding.ASCII.GetString(d!, at, end - at).Trim() is { Length: > 0 } text ? text : null;
        }
    }
}

/// <summary>蓝牙设备自己上报给 Windows 的电量（和“设置 → 蓝牙”里显示的一样）。</summary>
static class Bluetooth
{
    const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2", PresentKey = "System.Devices.Present", ContainerKey = "System.Devices.ContainerId";

    static IEnumerable<DeviceInformation> Find() => DeviceInformation.FindAllAsync(
            "System.Devices.DeviceInstanceId:~<\"BTH\"", [BatteryKey, PresentKey, ContainerKey], DeviceInformationKind.Device)
        .AsTask().GetAwaiter().GetResult().Where(d => d.Properties[BatteryKey] is byte);

    /// <summary>一个耳机在系统里是好几个设备节点，按 ContainerId（物理设备）合并，取最短的名字。</summary>
    public static IEnumerable<(string Id, string Name)> List() => Find()
        .GroupBy(d => $"{d.Properties[ContainerKey]}").Select(g => (g.Key, g.Select(d => d.Name).MinBy(n => n.Length)!));

    /// <summary>断开后 Windows 仍保留旧电量，所以只取在线的节点。</summary>
    public static double? Battery(string id) => Find()
        .Where(d => $"{d.Properties[ContainerKey]}" == id && d.Properties[PresentKey] is true)
        .Select(d => (double?)(byte)d.Properties[BatteryKey]).FirstOrDefault();
}

/// <summary>默认扬声器 / 麦克风的音量和静音状态。</summary>
static class Audio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class DeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints();
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { void Activate(in Guid iid, int context, nint args, out IAudioEndpointVolume volume); }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(); void UnregisterControlChangeNotify(); void GetChannelCount();
        void SetMasterVolumeLevel(); void SetMasterVolumeLevelScalar(); void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(); void SetChannelVolumeLevelScalar(); void GetChannelVolumeLevel(); void GetChannelVolumeLevelScalar();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, nint context); void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    public static string? Read(bool output) => Use(output, volume =>
    {
        volume.GetMute(out var mute);
        volume.GetMasterVolumeLevelScalar(out var level);
        return mute ? "静音" : $"{level * 100:0}%";
    });

    // 普通程序和通话程序用的可以是两个麦克风，要两个都静音才算
    static int[] Roles(bool output) => output ? [1] : [0, 2];

    public static bool? Muted(bool output)
    {
        var all = Roles(output).Select(role => Use(output, volume => { volume.GetMute(out var mute); return (bool?)mute; }, role)).ToList();
        return all.Contains(null) ? null : !all.Contains(false);
    }

    public static void Mute(bool output, bool on)
    {
        foreach (var role in Roles(output)) Use(output, volume => { volume.SetMute(on, 0); return on; }, role);
    }

    /// <summary>没有这种设备时返回默认值。</summary>
    static T? Use<T>(bool output, Func<IAudioEndpointVolume, T> use, int? role = null)
    {
        var enumerator = (IMMDeviceEnumerator)new DeviceEnumerator();
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(output ? 0 : 1, role ?? (output ? 1 : 2), out device) != 0) return default;
            device.Activate(typeof(IAudioEndpointVolume).GUID, 1, 0, out volume);
            return use(volume);
        }
        finally
        {
            if (volume is not null) Marshal.ReleaseComObject(volume);
            if (device is not null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }
}

static class Desktop
{
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(nint root, out nint scheme);
    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)] static extern uint PowerReadFriendlyName(nint root, nint scheme, nint sub, nint setting, StringBuilder name, ref uint bytes);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string? root, ref BinInfo info);
    [StructLayout(LayoutKind.Sequential)] struct BinInfo { public int Size; public long Bytes, Items; }

    public static string? PowerPlan()
    {
        if (PowerGetActiveScheme(0, out var scheme) != 0) return null;
        try
        {
            var name = new StringBuilder(256);
            var bytes = 512u;
            return PowerReadFriendlyName(0, scheme, 0, 0, name, ref bytes) == 0 ? name.ToString() : null;
        }
        finally { LocalFree(scheme); }
    }

    [DllImport("powrprof.dll")] static extern uint PowerEnumerate(nint root, nint scheme, nint sub, uint kind, uint index, out Guid id, ref uint bytes);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(nint root, in Guid scheme);

    public static void NextPowerPlan()
    {
        List<Guid> plans = [];
        var bytes = 16u;
        while (PowerEnumerate(0, 0, 0, 16, (uint)plans.Count, out var id, ref bytes) == 0) plans.Add(id); // 16 = ACCESS_SCHEME
        if (plans.Count < 2 || PowerSetActiveScheme(0, plans[(plans.IndexOf(PowerPlanId()) + 1) % plans.Count]) != 0) throw new InvalidOperationException();
    }

    public static Guid PowerPlanId()
    {
        if (PowerGetActiveScheme(0, out var scheme) != 0) throw new InvalidOperationException();
        try { return Marshal.PtrToStructure<Guid>(scheme); }
        finally { LocalFree(scheme); }
    }

    public static double? RecycleBinBytes()
    {
        var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(null, ref info) == 0 ? info.Bytes : null;
    }

    static GlobalSystemMediaTransportControlsSessionManager? _media;

    static bool IsPlaying(GlobalSystemMediaTransportControlsSession session) =>
        session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

    public static Task<string?> NowPlaying() => WithSession(async session =>
    {
        var info = await session.TryGetMediaPropertiesAsync();
        if (info is null || info.Title == "") return null;
        return (IsPlaying(session) ? "" : "⏸ ") + (info.Artist == "" ? info.Title : $"{info.Title} - {info.Artist}");
    });

    public static Task<string?> PlayState() => WithSession(session => Task.FromResult<string?>(IsPlaying(session) ? "播放" : "暂停"));

    /// <summary>没有正在放的，或者播放器不支持，返回 false。</summary>
    public static async Task<bool> Control(Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> act) =>
        await WithSession(async session => await act(session) ? "" : null) is not null;

    static async Task<string?> WithSession(Func<GlobalSystemMediaTransportControlsSession, Task<string?>> use)
    {
        try
        {
            _media ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return _media.GetCurrentSession() is { } session ? await use(session) : null;
        }
        catch (Exception) { _media = null; throw; } // 系统媒体服务重启后旧对象就失效了，下次重新获取
    }
}
