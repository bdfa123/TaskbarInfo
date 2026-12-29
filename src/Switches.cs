using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Media.Devices;

namespace TaskbarInfo;

/// <summary>可以点的本机项目。</summary>
static class Switches
{
    internal static readonly PowerRequest Awake = new("任务栏上的“防睡眠”开着");

    public static readonly Metric[] All =
    [
        OnOff("@sw_mute", "静音", () => Audio.Muted(output: true), on => Audio.Mute(output: true, on)),
        OnOff("@sw_mic", "麦克风静音", () => Audio.Muted(output: false), on => Audio.Mute(output: false, on)),
        Toggle("@sw_play", "播放/暂停", 1, Desktop.PlayState, _ => Desktop.Control(s => s.TryTogglePlayPauseAsync())),
        Do("@do_prev", "上一首", () => Desktop.Control(s => s.TrySkipPreviousAsync())),
        Do("@do_next", "下一首", () => Desktop.Control(s => s.TrySkipNextAsync())),
        Toggle("@sw_output", "音频输出", 5, AudioOutput.Current, _ => AudioOutput.Next(), key: () => Task.FromResult<string?>(AudioOutput.CurrentId())),
        OnOff("@sw_dark", "深色模式", Theme.IsDark, Theme.SetDark),
        OnOff("@sw_night", "夜间模式", NightLight.IsOn, NightLight.Set),
        OnOff("@sw_dnd", "勿扰", DoNotDisturb.IsOn, DoNotDisturb.Set),
        OnOff("@sw_hdr", "HDR", Hdr.IsOn, Hdr.Set),
        OnOff("@sw_awake", "防睡眠", () => Awake.On, on => Awake.On = on),
        // 鼠标键盘要是蓝牙的，关掉就点不回来了，所以先问一下
        Toggle("@sw_bt", "蓝牙", 5, async () => await BluetoothRadio() is { } r ? Text(r.State == RadioState.On) : null, SetBluetooth, confirm: "开"),
        Toggle("@power_plan", "电源计划", 10, () => Task.FromResult(Desktop.PowerPlan()), _ => { Desktop.NextPowerPlan(); return Task.CompletedTask; }, key: () => Task.FromResult<string?>($"{Desktop.PowerPlanId()}")),
        Do("@do_lock", "锁屏", () => Task.FromResult(LockWorkStation())),
        Do("@do_screen_off", "关屏幕", ScreenOff),
        Do("@do_screenshot", "截图", () => { PressKeys(0x5B, 0x10, 0x53); return Task.FromResult(true); }), // Win+Shift+S
    ];

    /// <summary>任务栏上只剩这些项目了。</summary>
    internal static void Forget(IEnumerable<string> shown)
    {
        if (Awake.On && !shown.Contains("@sw_awake")) Awake.On = false; // 看不到它开着，电脑会一直不睡
    }

    static string Text(bool on) => on ? "开" : "关";

    static Metric OnOff(string id, string name, Func<bool?> read, Action<bool> set) =>
        Toggle(id, name, 2, () => Task.FromResult(read() is { } on ? Text(on) : null), before => { set(before == "关"); return Task.CompletedTask; });

    /// <summary>切换后要读到变了才算成功：未公开的接口失灵时常常不报错，只是没反应。</summary>
    /// <param name="change">参数是切换之前的状态。</param>
    /// <param name="confirm">从这个状态切走要再点一下确认。</param>
    /// <param name="key">按什么判断变没变，默认就是显示的文字。</param>
    internal static Metric Toggle(string id, string name, int seconds, Func<Task<string?>> read, Func<string, Task> change, string? confirm = null, Func<Task<string?>>? key = null) =>
        new(id, "开关", name, seconds, read, Click: async confirmed =>
        {
            var before = await read() ?? throw new InvalidOperationException("没有可以切换的");
            if (before == confirm && !confirmed) return Pressed.Confirm;
            key ??= read;
            var old = await key();
            await change(before);
            for (var i = 0; await key() == old; i++)
            {
                if (i == 30) throw new TimeoutException("切换后没有变化");
                await Task.Delay(100);
            }
            return Pressed.Done;
        });

    static Metric Do(string id, string name, Func<Task<bool>> act) =>
        new(id, "开关", name, 3600, () => Task.FromResult<string?>("执行"), Click: async _ =>
            await act() ? Pressed.Done : throw new InvalidOperationException("没有成功"));

    static async Task<Radio?> BluetoothRadio() => (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

    static async Task SetBluetooth(string before)
    {
        // 第一次可能要弹窗问用户，必须在界面线程上调
        var access = await Application.Current.Dispatcher.Invoke(() => Radio.RequestAccessAsync().AsTask());
        if (access != RadioAccessStatus.Allowed) throw new UnauthorizedAccessException();
        await (await BluetoothRadio())!.SetStateAsync(before == "开" ? RadioState.Off : RadioState.On);
    }

    static async Task<bool> ScreenOff()
    {
        await Task.Delay(500); // 手还没离开鼠标，马上关会立刻又亮
        var window = Application.Current.Dispatcher.Invoke(() => new WindowInteropHelper(Application.Current.MainWindow).Handle);
        return PostMessageW(window, 0x112, 0xF170, 2); // WM_SYSCOMMAND, SC_MONITORPOWER, 关闭
    }

    static void PressKeys(params byte[] keys)
    {
        foreach (var key in keys) keybd_event(key, 0, 0, 0);
        foreach (var key in keys.Reverse()) keybd_event(key, 0, 2, 0);
    }

    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
}

/// <summary>默认播放设备。切换用的 IPolicyConfig 没有公开，EarTrumpet、SoundSwitch 用的也是它。</summary>
static class AudioOutput
{
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfig;

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        void M1(); void M2(); void M3(); void M4(); void M5(); void M6(); void M7(); void M8(); void M9(); void M10();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string device, int role);
    }

    static async Task<(List<(string Id, string Name)> All, int Current)> List()
    {
        var found = await DeviceInformation.FindAllAsync(DeviceClass.AudioRender);
        var all = found.Where(d => d.IsEnabled).Select(d => (d.Id, d.Name)).OrderBy(d => d.Name).ToList();
        var current = CurrentId();
        return (all, all.FindIndex(d => d.Id == current));
    }

    public static string CurrentId() => MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);

    public static async Task<string?> Current()
    {
        var (all, current) = await List();
        return current < 0 ? null : ShortNames([.. all.Select(d => d.Name)])[current];
    }

    public static async Task Next()
    {
        var (all, current) = await List();
        if (all.Count < 2) throw new InvalidOperationException("只有一个设备");
        // 形如 \\?\SWD#MMDEVAPI#{0.0.0.00000000}.{…}#{…}，这个接口只要中间那段
        var id = all[(current + 1) % all.Count].Id.Split('#')[2];
        var policy = (IPolicyConfig)new PolicyConfig();
        try { for (var role = 0; role < 3; role++) policy.SetDefaultEndpoint(id, role); }
        finally { Marshal.ReleaseComObject(policy); }
    }

    /// <summary>“扬声器 (Realtek(R) Audio)”只留“扬声器”；有重名的就留括号里的，免得分不清。</summary>
    internal static List<string> ShortNames(List<string> names)
    {
        var split = names.Select(name =>
        {
            var at = name.Length - 1;
            for (var depth = 0; at > 0 && name.EndsWith(')'); at--)
                if ((depth += name[at] switch { ')' => 1, '(' => -1, _ => 0 }) == 0) break;
            return at > 1 && name[at] == '(' ? (Name: name[..at].Trim(), Device: name[(at + 1)..^1]) : (Name: name, Device: name);
        }).ToList();
        return [.. split.Select(s => split.Count(o => o.Name == s.Name) > 1 ? s.Device : s.Name)];
    }
}

static class Theme
{
    const string Key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, string? lParam, uint flags, uint timeout, out nint result);

    public static bool? IsDark() => Registry.GetValue(Key, "AppsUseLightTheme", 1) is 0;

    public static void SetDark(bool on)
    {
        foreach (var name in new[] { "AppsUseLightTheme", "SystemUsesLightTheme" }) Registry.SetValue(Key, name, on ? 0 : 1);
        // 告诉已经打开的程序（WM_SETTINGCHANGE、WM_THEMECHANGED），卡住的程序不等
        SendMessageTimeoutW(0xFFFF, 0x1A, 0, "ImmersiveColorSet", 2, 200, out _);
        SendMessageTimeoutW(0xFFFF, 0x31A, 0, null, 2, 200, out _);
    }
}

/// <summary>
/// 夜间模式没有公开的接口，“设置”把状态存在注册表的一段二进制里，改它立即生效。
/// 26H2 起按设备另存一份，两份都要改。格式有一点认不出就既不显示也不写，免得写坏。
/// </summary>
static class NightLight
{
    const string Root = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current";
    const string Name = "windows.data.bluelightreduction.bluelightreductionstate"; // 按设备的那份后面还有 perdevice

    static readonly byte[] Head = [0x43, 0x42, 1, 0, 0x0A, 2, 1, 0, 0x2A, 6], Middle = [0x2A, 0x2B, 0x0E], Body = [0x43, 0x42, 1, 0],
        Active = [0x10, 0], Manual = [0xD0, 0x0A, 2], Changed = [0xC6, 0x14];

    /// <summary>Seconds 是写入时间；Tail 是我们不认识、要原样保留的结尾，其中最后 Outside 个字节不算在长度里。</summary>
    internal readonly record struct State(bool On, ulong Seconds, byte[] Tail, int Outside);

    static List<(string Key, State? State)> ReadAll()
    {
        using var root = Registry.CurrentUser.OpenSubKey(Root);
        return [.. (root?.GetSubKeyNames() ?? []).Where(n => n.Contains("$" + Name)).Select(n => $@"{Root}\{n}\{n[(n.IndexOf('$') + 1)..]}").Select(path =>
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            return (path, Parse(key?.GetValue("Data") as byte[] ?? []));
        })];
    }

    public static bool? IsOn()
    {
        var all = ReadAll();
        return all.Count == 0 || all.Any(s => s.State is null) ? null : all.MaxBy(s => s.State!.Value.Seconds).State!.Value.On;
    }

    public static void Set(bool on)
    {
        foreach (var (path, state) in ReadAll())
        {
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: true)!;
            key.SetValue("Data", Write(state!.Value, on, DateTimeOffset.UtcNow), RegistryValueKind.Binary);
        }
    }

    internal static State? Parse(byte[] data)
    {
        var at = 0;
        bool Take(byte[] expected)
        {
            if (!data.AsSpan(at).StartsWith(expected)) return false;
            at += expected.Length;
            return true;
        }
        ulong Number() // 每字节 7 位，最高位表示后面还有
        {
            var value = 0UL;
            for (var shift = 0; at < data.Length && shift < 64; shift += 7)
            {
                value |= (ulong)(data[at] & 0x7F) << shift;
                if (data[at++] < 0x80) break;
            }
            return value;
        }

        if (!Take(Head)) return null;
        var seconds = Number();
        if (!Take(Middle)) return null;
        var length = Number();
        var outside = data.Length - at - (long)length;
        if (outside is < 0 or > 8 || !Take(Body)) return null;
        var on = Take(Active);
        Take(Manual);
        if (!Take(Changed)) return null;
        Number();
        var tail = data[at..];
        return tail.Length >= outside && tail.Length < 16 && tail.All(b => b <= 1) ? new(on, seconds, tail, (int)outside) : null;
    }

    internal static byte[] Write(State old, bool on, DateTimeOffset now)
    {
        byte[] body = [.. Body, .. on ? Active : [], .. Manual, .. Changed, .. Number((ulong)now.ToFileTime()), .. old.Tail];
        // 时间不比原来的新，系统会当成过期的改回去
        var seconds = Math.Max((ulong)now.ToUnixTimeSeconds(), old.Seconds + 1);
        return [.. Head, .. Number(seconds), .. Middle, .. Number((ulong)(body.Length - old.Outside)), .. body];

        static IEnumerable<byte> Number(ulong value)
        {
            for (; value >= 0x80; value >>= 7) yield return (byte)(value | 0x80);
            yield return (byte)value;
        }
    }
}

/// <summary>请勿打扰。接口没有公开，YASB 等用的也是它。</summary>
static class DoNotDisturb
{
    const string Off = "Microsoft.QuietHoursProfile.Unrestricted", On = "Microsoft.QuietHoursProfile.PriorityOnly";

    [ComImport, Guid("F53321FA-34F8-4B7F-B9A3-361877CB94CF")] class QuietHoursSettings;

    [ComImport, Guid("6BFF4732-81EC-4FFB-AE67-B6C1BC29631F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IQuietHoursSettings
    {
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetProfile();
        void SetProfile([MarshalAs(UnmanagedType.LPWStr)] string profile);
    }

    static T Use<T>(Func<IQuietHoursSettings, T> use)
    {
        var settings = (IQuietHoursSettings)new QuietHoursSettings();
        try { return use(settings); }
        finally { Marshal.ReleaseComObject(settings); }
    }

    public static bool? IsOn() => Use(s => s.GetProfile()) != Off;
    public static void Set(bool on) => Use(s => { s.SetProfile(on ? On : Off); return 0; });
}

/// <summary>所有支持 HDR 的屏幕一起开关。结构和编号见 SDK 的 wingdi.h（24H2 起）。</summary>
static class Hdr
{
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] byte[] paths, ref uint modeCount, [Out] byte[] modes, nint topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo([In, Out] int[] packet);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(int[] packet);

    /// <summary>屏幕的标识（显卡两个数、屏幕一个数）和现在开没开。</summary>
    static List<(int[] Id, bool On)> Screens()
    {
        const int pathSize = 72, modeSize = 64, target = 20; // DISPLAYCONFIG_PATH_INFO 里 targetInfo 从第 20 字节开始
        if (GetDisplayConfigBufferSizes(2, out var paths, out var modes) != 0) return []; // 2：只要正在用的
        var buffer = new byte[paths * pathSize];
        if (QueryDisplayConfig(2, ref paths, buffer, ref modes, new byte[modes * modeSize], 0) != 0) return [];
        List<(int[], bool)> screens = [];
        for (var i = 0; i < paths; i++)
        {
            int[] id = [.. Enumerable.Range(0, 3).Select(n => BitConverter.ToInt32(buffer, i * pathSize + target + n * 4))];
            int[] info = [15, 36, .. id, 0, 0, 0, 0]; // GET_ADVANCED_COLOR_INFO_2
            if (DisplayConfigGetDeviceInfo(info) == 0 && (info[5] & 0x10) != 0) screens.Add((id, (info[5] & 0x20) != 0)); // 支持 HDR；用户打开了
        }
        return screens;
    }

    public static bool? IsOn() => Screens() is { Count: > 0 } screens ? screens.Any(s => s.On) : null;

    public static void Set(bool on)
    {
        foreach (var (id, _) in Screens())
            if (DisplayConfigSetDeviceInfo([16, 24, .. id, on ? 1 : 0]) is var error and not 0) throw new System.ComponentModel.Win32Exception(error); // SET_HDR_STATE
    }
}

/// <summary>不让电脑自动睡眠，屏幕照常关。本程序退出后自动失效。</summary>
sealed class PowerRequest(string reason)
{
    [StructLayout(LayoutKind.Sequential)] struct Context { public uint Version, Flags; public nint Reason, Unused1, Unused2; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint PowerCreateRequest(in Context context);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerSetRequest(nint request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerClearRequest(nint request, int type);

    readonly Lazy<nint> _request = new(() => PowerCreateRequest(new() { Flags = 1, Reason = Marshal.StringToHGlobalUni(reason) }));
    volatile bool _on;

    public bool On
    {
        get => _on;
        set
        {
            const int system = 1; // PowerRequestSystemRequired
            if (!(value ? PowerSetRequest(_request.Value, system) : PowerClearRequest(_request.Value, system))) throw new System.ComponentModel.Win32Exception();
            _on = value;
        }
    }
}
