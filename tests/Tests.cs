using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TaskbarInfo.Tests;

public class FormatTests
{
    [Theory]
    [InlineData("82", "%", "82%")]
    [InlineData("23.456", "°C", "23.5°C")]
    [InlineData("23.0", "°C", "23°C")]
    [InlineData("1234.56", "W", "1235 W")]
    [InlineData("-3.25", "°C", "-3.3°C")]
    [InlineData("on", "", "开")]
    [InlineData("not_home", "", "离家")]
    [InlineData("unavailable", "%", "—")]
    [InlineData("unknown", "", "—")]
    [InlineData("2026", "", "2026")]
    [InlineData("晴", "", "晴")]
    public void FormatsState(string state, string unit, string expected) =>
        Assert.Equal(expected, Entity.Format(state, unit));

    [Fact]
    public void ParsesEntityWithoutOptionalAttributes()
    {
        using var doc = JsonDocument.Parse("""{"entity_id":"sensor.x","state":"5","attributes":{"unit_of_measurement":null}}""");
        Assert.Equal(new Entity("sensor.x", "sensor.x", "5", ""), Entity.Parse(doc.RootElement));
    }
}

public class SwitchTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // 26H2 上关着时的真实样子：全局一份、按设备一份，结尾不同
    const string Shared = "434201000A0201002A06B5DCFDD5062A2B0E1043420100C614C3CCB2EC9CC9D4EE0100000000";
    const string PerDevice = "434201000A0201002A0680CB8DD6062A2B0E1143420100C614C3CCB2EC9CC9D4EE010100000000";

    [Theory]
    [InlineData(Shared, "00000000")]
    [InlineData(PerDevice, "0100000000")]
    public void NightLightIsRewrittenWithoutLosingAnything(string hex, string tail)
    {
        var off = NightLight.Parse(Convert.FromHexString(hex))!.Value;
        Assert.Equal((false, tail), (off.On, Convert.ToHexString(off.Tail)));

        var now = DateTimeOffset.FromUnixTimeSeconds((long)off.Seconds - 100); // 电脑的时间比存着的还早，也要写得更新
        var written = NightLight.Write(off, true, now);
        Assert.EndsWith(tail, Convert.ToHexString(written));
        Assert.Contains("434201001000D00A02C614", Convert.ToHexString(written)); // 开着、手动
        var on = NightLight.Parse(written)!.Value;
        Assert.Equal((true, off.Seconds + 1, off.Outside), (on.On, on.Seconds, on.Outside));

        var back = NightLight.Write(on, false, now.AddYears(1));
        Assert.Equal(written.Length - 2, back.Length);
        Assert.Equal((false, (ulong)now.AddYears(1).ToUnixTimeSeconds()), (NightLight.Parse(back)!.Value.On, NightLight.Parse(back)!.Value.Seconds));
    }

    /// <summary>格式变了要认不出来，不能崩，更不能照旧格式写回去。</summary>
    [Fact]
    public void UnknownNightLightFormatIsLeftAlone()
    {
        Assert.Null(NightLight.Parse([]));
        foreach (var hex in new[] { Shared, PerDevice })
        {
            var good = Convert.FromHexString(hex);
            for (var cut = 0; cut < good.Length; cut++) if (NightLight.Parse(good[..cut]) is { } state) Assert.True(cut >= good.Length - 3, $"截到 {cut} 字节也认了：{state}");
            Assert.Null(NightLight.Parse([.. good, .. new byte[9]]));
            foreach (var at in new[] { 0, 4, 9, 15, 19, 23 })
            {
                var bad = (byte[])good.Clone();
                bad[at] ^= 0x44;
                Assert.Null(NightLight.Parse(bad));
            }
        }
    }

    [Fact]
    public void AudioDeviceNamesAreShort()
    {
        Assert.Equal(["扬声器", "Digital Audio (S/PDIF)", "SAMSUNG", "耳机"], AudioOutput.ShortNames(["扬声器 (Realtek(R) Audio)", "Digital Audio (S/PDIF) (High Definition Audio Device)", "SAMSUNG (NVIDIA High Definition Audio)", "耳机"]));
        Assert.Equal(["Realtek(R) Audio", "USB Audio"], AudioOutput.ShortNames(["扬声器 (Realtek(R) Audio)", "扬声器 (USB Audio)"]));
    }

    /// <summary>系统更新后，未公开的接口常常不报错，只是没反应，不能当成切换好了。</summary>
    [Fact]
    public async Task SwitchThatDoesNotMoveIsAFailure()
    {
        var state = "开";
        var stuck = Switches.Toggle("@x", "x", 1, () => Task.FromResult<string?>(state), _ => Task.CompletedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => stuck.Click!(false));

        var missing = Switches.Toggle("@x", "x", 1, () => Task.FromResult<string?>(null), _ => throw new InvalidDataException());
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.Click!(false));

        var guarded = Switches.Toggle("@x", "x", 1, () => Task.FromResult<string?>(state), before => { state = before == "开" ? "关" : "开"; return Task.CompletedTask; }, confirm: "开");
        Assert.Equal((Pressed.Confirm, "开"), (await guarded.Click!(false), state));
        Assert.Equal((Pressed.Done, "关"), (await guarded.Click!(true), state));
        Assert.Equal((Pressed.Done, "开"), (await guarded.Click!(false), state)); // 打开不用确认
    }

    /// <summary>两台同型号的显示器名字一样，不能按名字判断切没切成。</summary>
    [Fact]
    public async Task DevicesWithTheSameNameCanBeSwitched()
    {
        var at = 0;
        var output = Switches.Toggle("@x", "x", 5, () => Task.FromResult<string?>("SAMSUNG"), _ => { at = 1 - at; return Task.CompletedTask; }, key: () => Task.FromResult<string?>($"{at}"));
        Assert.Equal(Pressed.Done, await output.Click!(false));
        Assert.Equal(1, at);
    }

    /// <summary>从任务栏上拿掉以后没有地方能看到它还开着，电脑会一直不睡。</summary>
    [Fact]
    public void KeepAwakeEndsWhenItLeavesTheBar()
    {
        Switches.Awake.On = true;
        Switches.Forget(["@cpu_temp", "@sw_awake"]);
        Assert.True(Switches.Awake.On);
        Switches.Forget(["@cpu_temp"]);
        Assert.False(Switches.Awake.On);
    }

    /// <summary>只读状态，不切换。</summary>
    [Fact]
    public async Task EverySwitchCanBeRead()
    {
        Assert.Equal(16, Switches.All.Length);
        Assert.Equal(16, Switches.All.Select(s => s.Id).Distinct().Count());
        foreach (var metric in Switches.All)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var text = await Task.Run(metric.Read);
            output.WriteLine($"{metric.Name}: {text ?? "（没有）"}  {clock.Elapsed.TotalMilliseconds:0.0} ms");
            Assert.NotNull(metric.Click);
        }
    }
}

public class MetricFormatTests
{
    [Theory]
    [InlineData(0, "0 KB/s")]
    [InlineData(500 * 1024, "500 KB/s")]
    [InlineData(1000 * 1024, "1.0 MB/s")]
    [InlineData(12.34 * 1048576, "12.3 MB/s")]
    [InlineData(250.0 * 1048576, "250 MB/s")]
    public void Rate(double bytes, string expected) => Assert.Equal(expected, Metrics.Rate(bytes));

    [Theory]
    [InlineData(0, "0 MB")]
    [InlineData(4.8 * 1073741824, "4.8 GB")]
    [InlineData(431.0 * 1073741824, "431 GB")]
    [InlineData(2.52 * 1099511627776, "2.5 TB")]
    public void Size(double bytes, string expected) => Assert.Equal(expected, Metrics.Size(bytes));

    [Theory]
    [InlineData(5, "5分")]
    [InlineData(125, "2时5分")]
    [InlineData(3000, "2天2时")]
    public void Uptime(int minutes, string expected) => Assert.Equal(expected, Metrics.Uptime(TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData("""{"entity_id":"weather.home","state":"partlycloudy","attributes":{"temperature":21.6}}""", "多云 22°")]
    [InlineData("""{"entity_id":"weather.home","state":"sunny","attributes":{}}""", "晴")]
    public void Weather(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, Entity.Parse(doc.RootElement).Display);
    }

    /// <summary>保存过的项目在换硬件后可能不存在，不能崩，也不能误当成 HA 实体去请求。</summary>
    [Theory]
    [InlineData("@已删除的项目")]
    [InlineData("@disktemp:abc")]
    [InlineData("@hw:/lpc/none/fan/9")]
    [InlineData("@bt:none")]
    [InlineData("sensor.phone")]
    public async Task UnknownOrUnconfiguredItemReadsAsMissing(string id) =>
        Assert.Null(await Metrics.Create(id, new Config()).Read());
}

public class ResilienceTests
{
    /// <summary>传感器进程卡在驱动里时管道不会断；不能一直显示最后一次的温度。</summary>
    [Fact]
    public async Task SilentSensorProcessCountsAsDisconnected()
    {
        var name = "TaskbarInfo.Test." + Guid.NewGuid();
        using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.Out);
        var receiving = HostSensors.ReceiveAsync(name, TimeSpan.FromSeconds(1));
        await server.WaitForConnectionAsync();
        await server.WriteAsync("[]\n"u8.ToArray());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiving.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>计划任务不写优先级就低于正常。读温度要逐个核心切过去读，核心被游戏占满时轮不到，界面等 10 秒没数据就显示“—”。</summary>
    [Fact]
    public void InstalledTasksRunAtNormalPriority()
    {
        var tasks = File.ReadAllText(InstallScript()).Split("Register-ScheduledTask $")[1..];
        Assert.Equal(2, tasks.Length);
        Assert.All(tasks, t => Assert.Matches(@"New-ScheduledTaskSettingsSet[^)]*(\([^)]*\)[^)]*)*-Priority [456]\b", t));
    }
    static string InstallScript([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "install.ps1");

    public class Broken : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => throw new InvalidOperationException("驱动出错");
    }

    [Fact]
    public void OneBrokenDeviceDoesNotStopTheSensorProcess() =>
        Assert.Empty(SensorHost.Read([System.Reflection.DispatchProxy.Create<LibreHardwareMonitor.Hardware.IHardware, Broken>()]));

    /// <summary>登录时网络常常还没连上；每 10 分钟才读一次的公网 IP 不能等 10 分钟再试。</summary>
    [Theory]
    [InlineData(600, true, 15_020)]
    [InlineData(600, false, 600_020)]
    [InlineData(2, true, 2_020)]
    public void RetriesSoonAfterFailure(int seconds, bool failed, int expected) =>
        Assert.Equal(expected, BarWindow.NextWait(seconds, failed, 0));

    /// <summary>增减硬盘或重启后 Windows 会重新编号，用编号会显示成另一块盘的温度。没有可读温度的硬盘时本测试不检查任何东西。</summary>
    [Fact]
    public void DiskIsNotIdentifiedByItsNumber() => Assert.All(DiskTemperature.List(), d =>
    {
        Assert.NotEqual($"{d.Index}", d.Id);
        Assert.NotNull(DiskTemperature.Read(d.Id));
    });
}

public class FreeAreaTests
{
    static (string, string, System.Windows.Rect) B(string id, double left, double right, string type = "Taskbar.TaskListButtonAutomationPeer") =>
        (id, type, new(left, 2088, right - left, 72));
    const string Tray = "SystemTray.NormalButton";
    static readonly Native.RECT Bar = new() { Left = 0, Top = 2088, Right = 3840, Bottom = 2160 };

    /// <summary>数字来自这台电脑的真实任务栏。</summary>
    [Fact]
    public void Centered() => Assert.Equal(new BarWindow.FreeArea(237, 1322, 2518, 3357), BarWindow.FreeArea.From(Bar,
        [B("WidgetsButton", 9, 237, "ToggleButton"), B("StartButton", 1322, 1390, "ToggleButton"), B("SearchButton", 1393, 1723, "ToggleButton"),
         B("Appid: Chrome", 1858, 1924), B("Appid: X", 2452, 2518), B("SystemTrayIcon", 3357, 3405, Tray), B("NotifyItemIcon", 3405, 3453, Tray)]));

    [Fact]
    public void LeftAlignedPutsWidgetsNextToTheTray() => Assert.Equal(new BarWindow.FreeArea(0, 6, 800, 3000), BarWindow.FreeArea.From(Bar,
        [B("StartButton", 6, 74, "ToggleButton"), B("Appid: X", 734, 800), B("WidgetsButton", 3000, 3340, "ToggleButton"), B("SystemTrayIcon", 3357, 3405, Tray)]));

    [Fact]
    public void WithoutWidgets() => Assert.Equal(new BarWindow.FreeArea(0, 1322, 1390, 3357), BarWindow.FreeArea.From(Bar,
        [B("StartButton", 1322, 1390, "ToggleButton"), B("SystemTrayIcon", 3357, 3405, Tray)]));

    /// <summary>搜索刚弹出的一瞬间真的读到过：357 个按钮，“开始”在 -2165，托盘在 -155。照着摆，信息栏会消失 3 秒。</summary>
    [Fact]
    public void ButtonsOutsideTheTaskbarAreIgnored() => Assert.Equal(new BarWindow.FreeArea(237, 1322, 2518, 3357), BarWindow.FreeArea.From(Bar,
        [B("WidgetsButton", -2680, -2452, "ToggleButton"), B("StartButton", -2165, -2097, "ToggleButton"), B("SystemTrayIcon", -155, -107, Tray),
         ("Close", "Button", new(3700, 0, 140, 60)), ("Appid: Y", "Taskbar.TaskListButtonAutomationPeer", new(3000, -72, 66, 72)),
         B("WidgetsButton", 9, 237, "ToggleButton"), B("StartButton", 1322, 1390, "ToggleButton"), B("Appid: X", 2452, 2518), B("SystemTrayIcon", 3357, 3405, Tray)]));

    /// <summary>explorer 重启到一半时读到的不完整结果不能用，否则会盖住图标。</summary>
    [Fact]
    public void IncompleteTaskbarIsIgnored()
    {
        Assert.Null(BarWindow.FreeArea.From(Bar, []));
        Assert.Null(BarWindow.FreeArea.From(Bar, [B("StartButton", 1322, 1390, "ToggleButton")]));
        Assert.Null(BarWindow.FreeArea.From(Bar, [B("SystemTrayIcon", 3357, 3405, Tray)]));
    }
}

public class DragOrderTests
{
    static readonly double[] Sizes = [50, 100, 50];

    [Theory]
    [InlineData(0, 25, 0)]
    [InlineData(0, 60, 0)]   // 刚进入更宽的邻居：此时换位，指针会落到邻居上，下一次又换回来
    [InlineData(0, 100, 1)]
    [InlineData(0, 999, 2)]
    [InlineData(2, 175, 2)]
    [InlineData(2, 99, 1)]
    [InlineData(2, -5, 0)]
    [InlineData(1, 60, 1)]
    public void IndexAt(int from, double at, int expected) => Assert.Equal(expected, DragOrder.IndexAt(Sizes, from, at));

    [Fact]
    public void NeverFlipsBackAtTheSamePosition()
    {
        for (var from = 0; from < 3; from++)
            for (double at = 0; at < 200; at++)
            {
                var to = DragOrder.IndexAt(Sizes, from, at);
                var moved = Sizes.ToList();
                moved.RemoveAt(from);
                moved.Insert(to, Sizes[from]);
                Assert.Equal(to, DragOrder.IndexAt(moved, to, at));
            }
    }
}

public class ConfigTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("taskbarinfo").FullName;
    string PathOf => Path.Combine(_dir, "config.json");
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void RoundTripsAndNeverStoresPlainToken()
    {
        var c = new Config { HaUrl = "http://ha:8123", Items = [new() { Id = "sensor.phone", Label = "手机" }] };
        c.SetToken("secret-token");
        c.Save(PathOf);
        Assert.DoesNotContain("secret-token", File.ReadAllText(PathOf));
        var back = Config.Load(PathOf);
        Assert.Equal("secret-token", back.GetToken());
        Assert.Equal("手机", Assert.Single(back.Items).Label);
    }

    [Fact]
    public void LoadsFileFromBeforeFontsExisted()
    {
        File.WriteAllText(PathOf, """{"HaUrl":"http://ha","HaTokenEncrypted":"","Items":[{"Id":"@gpu_temp","Label":"GPU"}]}""");
        var c = Config.Load(PathOf);
        Assert.Equal("GPU", Assert.Single(c.Items).Label);
        Assert.Equal(new Look(), c.Look);
        Assert.False(c.Items[0].Right);
    }

    [Fact]
    public void BrokenFileFallsBackToDefaultsAndIsKept()
    {
        File.WriteAllText(PathOf, "{ broken");
        Assert.Equal(4, Config.Load(PathOf).Items.Count);
        Assert.Equal("{ broken", File.ReadAllText(PathOf + ".bad"));
    }

    [Fact]
    public void UndecryptableTokenIsTreatedAsMissing() =>
        Assert.Equal("", new Config { HaTokenEncrypted = "bm90LWVuY3J5cHRlZA==" }.GetToken());
}

public class HomeAssistantTests : IDisposable
{
    readonly HttpListener _server;
    readonly string _url;

    /// <summary>有些端口段被系统或 Docker 保留着，碰上了就换一个。</summary>
    internal static HttpListener Listen(out string url)
    {
        while (true)
        {
            var server = new HttpListener();
            url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}/";
            server.Prefixes.Add(url);
            try { server.Start(); return server; }
            catch (HttpListenerException) { }
        }
    }

    public HomeAssistantTests()
    {
        _server = Listen(out _url);
        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
            {
                var ctx = await _server.GetContextAsync();
                var ok = ctx.Request.Headers["Authorization"] == "Bearer good";
                if (ctx.Request.Url!.AbsolutePath.EndsWith("moved")) { ctx.Response.Redirect("https://elsewhere/"); ctx.Response.Close(); continue; }
                ctx.Response.StatusCode = ok ? 200 : 401;
                const string one = """{"entity_id":"sensor.phone","state":"82","attributes":{"friendly_name":"手机电量","unit_of_measurement":"%"}}""";
                var body = Encoding.UTF8.GetBytes(ctx.Request.Url.AbsolutePath == "/api/states" ? $"[{one}]" : one);
                ctx.Response.Close(body, false);
            }
        });
    }
    public void Dispose() => _server.Close();

    /// <summary>一个假的 HA：记下收到的命令，过一会儿才报告新状态。</summary>
    static HttpListener Fake(string id, string state, string next, string attributes, List<string> posts, out string url, int status = 200)
    {
        var server = Listen(out url);
        _ = Task.Run(async () =>
        {
            var at = DateTime.MaxValue;
            while (server.IsListening)
            {
                var ctx = await server.GetContextAsync();
                if (ctx.Request.HttpMethod == "POST")
                {
                    posts.Add($"{ctx.Request.Url!.AbsolutePath} {await new StreamReader(ctx.Request.InputStream).ReadToEndAsync()}");
                    at = DateTime.Now.AddMilliseconds(700);
                    ctx.Response.StatusCode = status;
                    ctx.Response.Close("[]"u8.ToArray(), false);
                    continue;
                }
                ctx.Response.Close(Encoding.UTF8.GetBytes($$"""{"entity_id":"{{id}}","state":"{{(DateTime.Now >= at ? next : state)}}","attributes":{{attributes}}}"""), false);
            }
        });
        return server;
    }

    /// <summary>设备报告新状态比命令返回晚，要等到真的变了再读，否则会显示成没切换。</summary>
    [Fact]
    public async Task PressWaitsForTheNewState()
    {
        List<string> posts = [];
        using var server = Fake("light.desk", "off", "on", "{}", posts, out var url);
        var config = new Config { HaUrl = url };
        config.SetToken("good");
        var metric = Metrics.Create("light.desk", config);
        Assert.Equal("关", await metric.Read());
        Assert.Equal(Pressed.Done, await metric.Click!(false));
        Assert.Equal("开", await metric.Read());
        Assert.Equal(["""/api/services/light/toggle {"entity_id":"light.desk"}"""], posts);
    }

    [Theory]
    [InlineData("lock.door", "locked", "{}", "lock/unlock")]
    [InlineData("cover.garage", "closed", """{"device_class":"garage"}""", "cover/toggle")]
    [InlineData("valve.water", "open", "{}", "valve/toggle")]
    public async Task RiskyOnesNeedConfirmation(string id, string state, string attributes, string action)
    {
        List<string> posts = [];
        using var server = Fake(id, state, "x", attributes, posts, out var url);
        Assert.Equal(Pressed.Confirm, await HomeAssistant.PressAsync(url, "good", id, confirmed: false));
        Assert.Empty(posts);
        Assert.Equal(Pressed.Done, await HomeAssistant.PressAsync(url, "good", id, confirmed: true));
        Assert.StartsWith($"/api/services/{action} ", Assert.Single(posts));
    }

    /// <summary>命令已经发到，只是后面读状态出错，不能说失败，否则再点一次又切回去了。</summary>
    [Fact]
    public async Task SentCommandIsNotReportedAsFailed()
    {
        List<string> posts = [];
        using var server = Respond(posts, out var url, sent => sent ? (502, "") : (200, Off));
        Assert.Equal(Pressed.Done, await HomeAssistant.PressAsync(url, "good", "switch.x", false));
        Assert.Single(posts);
    }

    /// <summary>HA 反应慢的时候，每读一次都要等很久，不能让格子一直点不了。</summary>
    [Fact]
    public async Task WaitingForTheNewStateHasALimit()
    {
        List<string> posts = [];
        using var server = Respond(posts, out var url, _ => (200, Off), delay: 1000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await HomeAssistant.PressAsync(url, "good", "switch.x", false);
        Assert.InRange(clock.Elapsed.TotalSeconds, 4, 8);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"3\"")]
    public async Task OddSupportedFeaturesAreIgnored(string value)
    {
        using var server = Respond([], out var url, _ => (200, """{"entity_id":"sensor.x","state":"21","attributes":{"supported_features":VALUE}}""".Replace("VALUE", value)));
        Assert.Equal("21", (await HomeAssistant.GetAsync(url, "good", "sensor.x")).Display);
    }

    [Fact]
    public async Task PressWithBadAnswerOrTokenIsAFailure()
    {
        using var server = Respond([], out var url, _ => (200, "<html>"));
        Assert.IsAssignableFrom<JsonException>(await Record.ExceptionAsync(() => HomeAssistant.PressAsync(url, "good", "switch.x", false)));
        Assert.IsType<HttpRequestException>(await Record.ExceptionAsync(() => Metrics.Create("switch.x", new Config { HaUrl = _url, HaTokenEncrypted = "bm90LWVuY3J5cHRlZA==" }).Click!(false)));
        Assert.IsType<UriFormatException>(await Record.ExceptionAsync(() => Metrics.Create("switch.x", new Config()).Click!(false)));
    }

    const string Off = """{"entity_id":"switch.x","state":"off","attributes":{}}""";

    /// <summary>读状态时返回什么由测试决定；delay 是发过命令之后每次读的耗时。</summary>
    static HttpListener Respond(List<string> posts, out string url, Func<bool, (int Status, string Body)> get, int delay = 0)
    {
        var server = Listen(out url);
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                var ctx = await server.GetContextAsync();
                if (ctx.Request.HttpMethod == "POST") { posts.Add(ctx.Request.Url!.AbsolutePath); ctx.Response.Close("[]"u8.ToArray(), false); continue; }
                if (posts.Count > 0) await Task.Delay(delay);
                var (status, body) = get(posts.Count > 0);
                ctx.Response.StatusCode = status;
                ctx.Response.Close(Encoding.UTF8.GetBytes(body), false);
            }
        });
        return server;
    }

    [Theory]
    [InlineData("curtain", false)]
    [InlineData("blind", false)]
    [InlineData("shutter", false)]
    [InlineData("garage", true)]
    [InlineData("", true)] // 自建的车库门常常不填，宁可多点一下
    public void UnknownCoversNeedConfirmation(string deviceClass, bool risky) =>
        Assert.Equal(risky, HomeAssistant.IsRisky(new Entity("cover.x", "", "closed", "", 0, deviceClass)));

    /// <summary>设备不在线时 HA 也返回成功，不拦下来就会看起来点了没反应。</summary>
    [Fact]
    public async Task UnavailableOrRefusedIsAFailure()
    {
        List<string> posts = [];
        using (Fake("switch.x", "unavailable", "", "{}", posts, out var url))
            await Assert.ThrowsAsync<HttpRequestException>(() => HomeAssistant.PressAsync(url, "good", "switch.x", false));
        Assert.Empty(posts);
        using (Fake("climate.x", "off", "", "{}", posts, out var url, status: 400))
            await Assert.ThrowsAsync<HttpRequestException>(() => HomeAssistant.PressAsync(url, "good", "climate.x", false));
    }

    [Theory]
    [InlineData("switch.x", "on", 0, "switch/toggle", false)]
    [InlineData("cover.x", "closed", 0, "cover/toggle", true)]
    [InlineData("lock.x", "unlocked", 0, "lock/lock", false)] // 上锁不用确认
    [InlineData("lock.x", "jammed", 0, null, false)]
    [InlineData("switch.x", "unknown", 0, null, false)]
    [InlineData("button.x", "unknown", 0, "button/press", false)] // 还没按过
    [InlineData("scene.x", "2026-12-01T00:00:00+00:00", 0, "scene/turn_on", false)]
    [InlineData("script.x", "off", 0, "script/turn_on", false)]
    [InlineData("group.x", "on", 0, "homeassistant/turn_off", false)]
    [InlineData("group.x", "home", 0, null, false)]
    [InlineData("water_heater.x", "eco", 0, "water_heater/turn_off", true)]
    [InlineData("siren.x", "off", 0, "siren/toggle", true)]
    [InlineData("siren.x", "on", 0, "siren/toggle", false)] // 关掉警笛不用确认
    [InlineData("media_player.tv", "off", 128 | 256 | 1, "media_player/toggle", false)]
    [InlineData("media_player.speaker", "playing", 1 | 16384, "media_player/media_play_pause", false)]
    public void ChoosesTheAction(string id, string state, int features, string? action, bool risky)
    {
        var entity = new Entity(id, "", state, "", features);
        Assert.Equal((action, risky), (HomeAssistant.ActionFor(entity), HomeAssistant.IsRisky(entity)));
        Assert.True(HomeAssistant.CanPress(id));
    }

    [Theory]
    [InlineData("sensor.x")]
    [InlineData("binary_sensor.x")]
    [InlineData("alarm_control_panel.x")]
    [InlineData("update.x")]
    [InlineData("number.x")]
    public void OthersAreReadOnly(string id) => Assert.Null(Metrics.Create(id, new Config()).Click);

    [Theory]
    [InlineData("scene.x", "2026-12-01T00:00:00+00:00", "执行")]
    [InlineData("button.x", "unknown", "执行")]
    [InlineData("button.x", "unavailable", "—")]
    [InlineData("script.x", "off", "执行")]
    [InlineData("script.x", "on", "运行中")]
    [InlineData("automation.x", "off", "关")]
    [InlineData("cover.x", "opening", "正在开")]
    [InlineData("lock.x", "locked", "已锁")]
    [InlineData("climate.x", "cool", "制冷")]
    public void ShowsWhatPressingMeans(string id, string state, string expected) => Assert.Equal(expected, new Entity(id, "", state, "").Display);

    [Fact]
    public async Task ReadsAllAndSingle()
    {
        Assert.Equal("手机电量", Assert.Single(await HomeAssistant.GetAllAsync(_url, "good")).Name);
        Assert.Equal("82%", (await HomeAssistant.GetAsync(_url, "good", "sensor.phone")).Display);
    }

    /// <summary>设置窗口点“连接”只接住 IsExpected 的异常，漏一种程序就会崩溃。</summary>
    [Theory]
    [InlineData("localhost:8123", "good")]
    [InlineData("192.168.1.10:8123", "good")]
    [InlineData("ftp://ha", "good")]
    [InlineData("乱写", "good")]
    [InlineData("http://127.0.0.1:1", "good")]
    [InlineData("http://127.0.0.1:1", "bro\nken")]
    public async Task BadAddressOrTokenIsAnExpectedFailure(string url, string token)
    {
        var e = await Record.ExceptionAsync(() => HomeAssistant.GetAsync(url, token, "sensor.phone"));
        Assert.True(HomeAssistant.IsExpected(e!), e?.GetType().Name);
    }

    [Fact]
    public async Task ReportsBadTokenAndRedirect()
    {
        Assert.Contains("401", (await Assert.ThrowsAsync<HttpRequestException>(() => HomeAssistant.GetAllAsync(_url, "bad"))).Message);
        Assert.Contains("elsewhere", (await Assert.ThrowsAsync<HttpRequestException>(
            () => HomeAssistant.GetAsync(_url, "good", "moved"))).Message);
    }
}

/// <summary>WPF 一个进程只能有一个 Application，所以界面测试共用这一个，用真实的 RunApp 启动。</summary>
public sealed class UiApp : IDisposable
{
    readonly Thread _thread;
    readonly TaskCompletionSource _started = new();
    public SynchronizationContext? StartupContext { get; private set; }

    public UiApp()
    {
        Config.DefaultPath = Path.Combine(Directory.CreateTempSubdirectory("TaskbarInfo.Tests").FullName, "config.json");
        _thread = new Thread(() => Program.RunApp(() =>
        {
            StartupContext = SynchronizationContext.Current;
            _started.SetResult();
        }));
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Task.Wait(TimeSpan.FromSeconds(10));
    }

    public Task RunAsync(Func<Task> action) => System.Windows.Application.Current.Dispatcher.InvokeAsync(action).Task.Unwrap();
    public void Run(Action action) => System.Windows.Application.Current.Dispatcher.Invoke(action);

    public void Dispose()
    {
        Run(System.Windows.Application.Current.Shutdown);
        _thread.Join(TimeSpan.FromSeconds(10));
    }
}

public class UiTests(UiApp ui) : IClassFixture<UiApp>
{
    /// <summary>窗口必须在消息循环里创建，否则 await 之后会落到后台线程，HA 数值永远不更新。</summary>
    [Fact]
    public void StartupRunsWithUiSynchronizationContext() =>
        Assert.IsType<System.Windows.Threading.DispatcherSynchronizationContext>(ui.StartupContext);

    [Fact]
    public void RenameIsKeptWithoutLeavingTheTextBox() => WithSettings((_, box) =>
    {
        box.Text = "新名";
        Assert.Equal("新名", ((SettingsWindow.Row)box.DataContext).Item.Label);
    });

    /// <summary>一项都没有时任务栏上留一个“＋”，否则没有地方能打开设置。</summary>
    [Fact]
    public void EmptyBarKeepsAnEntrance() => WithBar((bar, _) =>
    {
        Assert.Equal(System.Windows.Visibility.Collapsed, bar._add.Visibility);
        bar.Apply(new Config());
        Assert.Equal(System.Windows.Visibility.Visible, bar._add.Visibility);
        bar._panel.UpdateLayout();
        Assert.True(bar._add.ActualHeight > 20);
        Assert.NotNull(((System.Windows.UIElement)bar._add.Parent).InputHitTest(new(20, 20)));
        bar.Apply(Bar("a", ""));
        Assert.Equal(System.Windows.Visibility.Collapsed, bar._add.Visibility);
    });

    static void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void ClearCanBeUndone() => WithSettings(new Config { HaUrl = "http://127.0.0.1:1", Items = Bar("ab", "x").Items, Look = new() { ValueSize = 15 } }, null, w =>
    {
        w.ShowEntities([new("@a", "原名", "1", ""), new("@n", "n", "1", "")]);
        w.Shown.Items.OfType<SettingsWindow.Row>().First().Label = "改";
        Click(w.Clear);
        Assert.Equal("左右", Rows(w));
        Assert.False(Choice(w, "@a").Selected);
        Assert.Equal("撤销", w.Clear.Content);
        Click(w.Clear);
        Assert.Equal("左改b右x", Rows(w));
        Assert.True(Choice(w, "@a").Selected);
        Assert.Equal("全部清除", w.Clear.Content);

        Click(w.Clear);
        Choice(w, "@n").Selected = true; // 又加了别的，就不能再撤销了
        Assert.Equal("全部清除", w.Clear.Content);
        Choice(w, "@n").Selected = false;
        Assert.False(w.Clear.IsEnabled); // 没有可清的
        w.Close();
        var saved = Config.Load();
        Assert.Empty(saved.Items);
        Assert.Equal(("http://127.0.0.1:1", 15), (saved.HaUrl, saved.Look.ValueSize)); // 只清显示的项目
    });

    /// <summary>真的接上任务栏：清空后两侧的空位数变多，按位置选进去，存下来的就是看到的顺序。</summary>
    [Fact]
    public void PickingBySlotOnARealBar() => WithBarAndSettings(Bar("ab", "x"), 300, 200, (bar, w, idle) =>
    {
        var slot = bar._panel.SlotWidth;
        int Empties(bool right) => w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => e.Right == right);
        Assert.Equal(((int)((300.5 - 80) / slot), (int)((200.5 - 40) / slot)), (Empties(false), Empties(true)));
        w.ShowEntities([new("@c", "c", "1", ""), new("@d", "d", "1", ""), new("@w", "一个名字特别特别长的实体", "1", "")]);

        Assert.True(w.Pick(w.Shown.Items.OfType<SettingsWindow.Empty>().First(e => e.Right), Choice(w, "@c")));
        idle();
        Assert.Equal("ab|xc", Visible(bar));
        Assert.True(w.Pick(w.Shown.Items.OfType<SettingsWindow.Row>().First(), Choice(w, "@d"))); // 换掉第一个
        idle();
        Assert.Equal("db|xc", Visible(bar));
        Assert.Equal("左db右xc", Rows(w));
        Assert.Equal(["1", "2"], w.Shown.Items.OfType<SettingsWindow.Row>().Take(2).Select(r => r.Number));

        // 太宽的换不进去，原样不动
        bar._panel.SetRoom(100, 200);
        idle();
        Assert.False(w.Pick(w.Shown.Items.OfType<SettingsWindow.Row>().First(), Choice(w, "@w")));
        Assert.Equal((true, "放不下"), (Choice(w, "@w").Refused, Choice(w, "@w").Line));
        Assert.Equal("左db右xc", Rows(w));

        Click(w.Clear);
        idle();
        Assert.Equal("|", Visible(bar));
        Assert.Equal(((int)(100.5 / slot), (int)(200.5 / slot)), (Empties(false), Empties(true)));
        Assert.Equal([Empties(false), Empties(true)], w.Shown.Items.OfType<SettingsWindow.Side>().Select(s => s.Count));
    });

    /// <summary>借来的列在它现在显示的那一侧；在那一侧按位置改过以后就住下，位置和看到的一样。</summary>
    [Fact]
    public void BorrowedRowsAreListedWhereTheyShow() => WithBarAndSettings(Bar("abcd", "x"), 100, 200, (bar, w, idle) =>
    {
        w.ShowEntities([new("@n", "n", "1", "")]);
        var config = new Config();
        w.Preview += c => config = c;
        string Saved() => string.Concat(config.Items.Select(i => i.Label + (i.Right ? ">" : "")));
        Assert.Equal("ab|cdx", Visible(bar));
        Assert.Equal("左ab右cdx", Rows(w));

        w.LabelSize.Value = 10; // 只改字号，借来的还记着自己是左侧的
        idle();
        Assert.Equal("abcdx>", Saved());

        Assert.True(w.Pick(w.Shown.Items.OfType<SettingsWindow.Row>().Single(r => r.Label == "d"), Choice(w, "@n")));
        idle();
        Assert.Equal("左ab右cnx", Rows(w));
        Assert.Equal("ab|cnx", Visible(bar));
        Assert.Equal("abc>n>x>", Saved());
        Assert.DoesNotContain(w.Shown.Items.OfType<SettingsWindow.Row>(), r => r.Borrowed);
    });

    /// <summary>随便怎么操作，设置里列的都要和任务栏上看得见的一模一样，存下来的也不能丢项。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SettingsAlwaysMatchTheBar(int seed) => WithBarAndSettings(Bar("abcde", "xy"), 260, 260, (bar, w, idle) =>
    {
        var random = new Random(seed);
        var names = "abcdefghxyz".Select(c => new string(c, 1 + (c - 'a') % 5)).ToArray();
        w.ShowEntities(names.Select(n => new Entity($"@{n[0]}", n, "1", "")));
        w.Search.Text = "Home Assistant";
        var config = new Config();
        w.Preview += c => config = c;
        T Any<T>(IEnumerable<T> from) => from.ElementAt(random.Next(from.Count()));
        for (var step = 0; step < 120; step++)
        {
            w.UpdateLayout();
            var rows = w.Shown.Items.OfType<SettingsWindow.Row>().ToList();
            var slots = w.Shown.Items.OfType<SettingsWindow.Slot>().ToList();
            var choices = w.Choices.Items.OfType<SettingsWindow.Choice>().ToList();
            var did = "";
            var before = bar._panel.Hidden.Count;
            switch (random.Next(10))
            {
                case 0 or 1 when slots.Count > 0 && choices.Any(c => !c.Selected):
                    var (slot, pick) = (Any(slots), Any(choices.Where(c => !c.Selected)));
                    var (side, number, hidden) = (slot is SettingsWindow.Row r ? r.OnRight : ((SettingsWindow.Empty)slot).Right, slot.Number, slot is SettingsWindow.Row { Hidden: true });
                    did = $"把 {pick} 放到 {(side ? "右" : "左")}{number}";
                    if (w.Pick(slot, pick))
                    {
                        idle();
                        var placed = w.Shown.Items.OfType<SettingsWindow.Row>().Single(x => x.Item.Id == pick.Id);
                        // 空出来的地方让原先放不下的显示出来时，它在右侧排最前，编号会顺延
                        if (slot is SettingsWindow.Empty || hidden || bar._panel.Hidden.Count < before) number = placed.Number;
                        Assert.Equal((did, side, number), (did, placed.OnRight, placed.Number)); // 换到哪个位置就在哪个位置
                    }
                    break;
                case 2 when rows.Count > 0:
                    var row = Any(rows);
                    did = $"拖 {row}";
                    var home = row.OnRight;
                    w._dragRow = row;
                    for (var i = 0; i < 3; i++) { w.DragTo(row, random.Next(-20, 1200), home); if (random.Next(2) == 0) idle(); }
                    w.OnDragLost(null, null);
                    break;
                case 9 when rows.Count > 0 && Any(rows) is var other && w.CanSwitch(other):
                    did = $"{other} 移到另一侧";
                    var from = other.OnRight;
                    w.Switch(other);
                    idle();
                    Assert.Equal((did, !from), (did, other.OnRight));
                    break;
                case 3 when choices.Count > 0:
                    var choice = Any(choices);
                    did = $"开关 {choice}";
                    choice.Selected = !choice.Selected;
                    break;
                case 4 when random.Next(4) == 0 && w.Clear.IsEnabled:
                    did = "清除或撤销";
                    Click(w.Clear);
                    if (random.Next(2) == 0) { idle(); Click(w.Clear); }
                    break;
                case 5: did = "字号"; w.ValueSize.Value = random.Next(9, 21); break;
                case 6: did = "空位"; bar._panel.SetRoom(random.Next(0, 420), random.Next(0, 420)); break;
                case 7 when bar._panel.Children.Count > 0:
                    bar._panel.UpdateLayout();
                    var cell = Any(bar._panel.Children.Cast<BarWindow.Cell>().Except(bar._panel.Hidden).DefaultIfEmpty((BarWindow.Cell)bar._panel.Children[0]));
                    did = $"任务栏上拖 {cell.Item.Label}";
                    Press(cell);
                    bar._dragMoved = true;
                    bar.DragTo(cell, random.Next(0, 600));
                    bar._panel.ReleaseMouseCapture();
                    break;
                case 8 when rows.Count > 0: did = "改名"; Any(rows).Label = Any(names) + random.Next(9); break;
            }
            idle();
            bar._panel.UpdateLayout();
            idle();

            string Shown(bool right) => string.Concat(w.Shown.Items.OfType<SettingsWindow.Row>().Where(r => !r.Hidden && r.OnRight == right).Select(r => r.Item.Id));
            string OnBar(bool right) => string.Concat(bar._panel.Visible(right).Select(c => c.Item.Id));
            var where = $"第 {step} 步 {did}";
            if (did.StartsWith('把') || did.StartsWith('拖') || did.EndsWith("另一侧")) Assert.True(bar._panel.Hidden.Count <= before, $"{where}：多了放不下的");
            Assert.Equal((where, OnBar(false), OnBar(true)), (where, Shown(false), Shown(true)));
            Assert.Equal(bar._panel.Free, (w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => !e.Right), w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => e.Right)));
            Assert.Equal(bar._panel.Hidden.Select(c => c.Item.Id).Order(), w.Shown.Items.OfType<SettingsWindow.Row>().Where(r => r.Hidden).Select(r => r.Item.Id).Order());
            var ids = w.Shown.Items.OfType<SettingsWindow.Row>().Select(r => r.Item.Id).Order().ToList();
            Assert.Equal(ids.Distinct(), ids);
            if (config.Items.Count > 0) Assert.Equal(ids, config.Items.Select(i => i.Id).Order());
            foreach (var header in w.Shown.Items.OfType<SettingsWindow.Side>())
                Assert.Equal(Enumerable.Range(1, header.Count).Select(n => $"{n}"), w.Shown.Items.Cast<object>().SkipWhile(o => o != header).Skip(1).TakeWhile(o => o is SettingsWindow.Slot).Cast<SettingsWindow.Slot>().Select(s => s.Number).Where(n => n != ""));
        }
    });

    static SettingsWindow.Row RowOf(SettingsWindow w, string label) => w.Shown.Items.OfType<SettingsWindow.Row>().Single(r => r.Label == label);

    static double Top(SettingsWindow w, object item)
    {
        w.UpdateLayout();
        var box = (System.Windows.FrameworkElement)w.Shown.ItemContainerGenerator.ContainerFromItem(item);
        return box.TranslatePoint(default, (System.Windows.UIElement)System.Windows.Media.VisualTreeHelper.GetParent(box)).Y;
    }

    /// <summary>换边后空位数跟着变，标题会移动；鼠标不动时这一行不能左右来回翻。</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(20)]
    [InlineData(40)]
    public void DraggingOverTheHeaderIsStable(double offset) => WithBarAndSettings(Bar("ab", "x"), 300, 300, (bar, w, idle) =>
    {
        var a = RowOf(w, "a");
        var y = Top(w, w.Shown.Items.OfType<SettingsWindow.Side>().Last()) + offset;
        w._dragRow = a;
        List<string> seen = [];
        for (var i = 0; i < 6; i++) { w.DragTo(a, y, home: false); idle(); w.UpdateLayout(); seen.Add(Rows(w)); }
        Assert.StartsWith("左b右", Assert.Single(seen.Distinct()));
        w.OnDragLost(null, null);
        Assert.Equal(bar._panel.Free, (w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => !e.Right), w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => e.Right))); // 松手后补上
    });

    /// <summary>右侧已经排满（有一格是借来的），移过去只能拒绝，不能看起来成功了却没过去。</summary>
    [Fact]
    public void SwitchingToAFullSideIsRefused() => WithBarAndSettings(Bar("abc", "x"), 100, 100, (bar, w, idle) =>
    {
        Assert.Equal("左ab右cx", Rows(w));
        Assert.False(w.CanSwitch(RowOf(w, "a")));
        w.DragTo(RowOf(w, "a"), 9999, home: false);
        idle();
        Assert.Equal("左ba右cx", Rows(w));
        Assert.True(w.Shown.Items.OfType<SettingsWindow.Side>().Last().Full);
        Assert.Equal("ba|cx", Visible(bar));
    });

    /// <summary>名字越打越长，这一格会被挪到另一侧；打字的时候输入框不能因此关掉。</summary>
    [Fact]
    public void RenamingIsNotInterruptedByTheBar() => WithBarAndSettings(Bar("ab", "xyz"), 300, 130, (bar, w, idle) =>
    {
        w.IsEnabled = false; // 不让输入框去抢系统的键盘焦点，那会打断正在用电脑的人，也会被别的窗口抢走
        w.UpdateLayout();
        var row = RowOf(w, "z");
        row.Editing = true;
        idle();
        foreach (var letter in "一二三四五六")
        {
            var box = FindAll<System.Windows.Controls.TextBox>(w.Shown).Single(b => b.DataContext == row && b.IsVisible);
            box.SelectedText = $"{letter}";
            box.CaretIndex = box.Text.Length;
            idle();
            w.UpdateLayout();
            Assert.Equal($"左ab右xy{row.Label}", Rows(w)); // 行一挪动，输入框就会失去焦点而关掉
        }
        Assert.Equal("ab一二三四五六|xy", Visible(bar));
        Assert.Equal("一二三四五六", row.Label);
        Assert.True(row.Editing);
        row.Editing = false;
        Assert.Equal("左ab一二三四五六右xy", Rows(w)); // 改完再跟上
    });

    /// <summary>左侧刚空出一点地方、借出去的还没回来，这时往左侧空位选的要留在左侧。</summary>
    [Fact]
    public void PickedItemStaysOnItsSide() => WithBarAndSettings(new Config
    {
        Items = [new() { Id = "@a", Label = "a" }, new() { Id = "@b", Label = "b" }, new() { Id = "@c", Label = "内存占用率" }, new() { Id = "@x", Label = "x", Right = true }],
    }, 100, 300, (bar, w, idle) =>
    {
        w.ShowEntities([new("@n", "n", "1", "")]);
        bar._panel.SetRoom(80 + ((BarWindow.Cell)bar._panel.Children[2]).DesiredSize.Width + 15, 300);
        idle();
        Assert.Equal("左ab右内存占用率x", Rows(w));
        Assert.True(w.Pick(w.Shown.Items.OfType<SettingsWindow.Empty>().First(e => !e.Right), Choice(w, "@n")));
        idle();
        Assert.Equal("abn|内存占用率x", Visible(bar));
    });

    /// <summary>换成窄的以后空出来的地方，不能让原先放不下的插队，把看得见的挤掉。</summary>
    [Fact]
    public void PickingDoesNotPushOutVisibleItems() => WithBarAndSettings(new Config
    {
        Items = [new() { Id = "@w", Label = "一二三四五六七" }, new() { Id = "@h", Label = "hhhhhhhh" }, new() { Id = "@b", Label = "b" }],
    }, 10, 0, (bar, w, idle) =>
    {
        w.ShowEntities([new("@n", "n", "1", "")]);
        bar._panel.SetRoom(((BarWindow.Cell)bar._panel.Children[0]).DesiredSize.Width + 41, 0);
        idle();
        Assert.Equal("一二三四五六七b|", Visible(bar));
        Assert.True(w.Pick(RowOf(w, "一二三四五六七"), Choice(w, "@n")));
        idle();
        Assert.StartsWith("nb", Visible(bar));
    });

    [Fact]
    public void DraggingPastHiddenRowsIsNotAChange() => WithBarAndSettings(Bar("abc", ""), 100, 0, (bar, w, idle) =>
    {
        var changes = 0;
        w.Preview += _ => changes++;
        var y = Top(w, RowOf(w, "c")) + 47;
        for (var i = 0; i < 3; i++) { w.DragTo(RowOf(w, "b"), y, home: false); idle(); w.UpdateLayout(); }
        Assert.Equal(0, changes);
    });

    [Fact]
    public void DraggingRowsBesideBorrowedOnes() => WithBarAndSettings(Bar("abc", "xy"), 100, 200, (bar, w, idle) =>
    {
        SettingsWindow.Row Row(string label) => w.Shown.Items.OfType<SettingsWindow.Row>().Single(i => i.Label == label);
        double Y(SettingsWindow.Row row) => (System.Windows.FrameworkElement)w.Shown.ItemContainerGenerator.ContainerFromItem(row) is var r
            ? r.TranslatePoint(new(0, r.ActualHeight / 2), (System.Windows.UIElement)System.Windows.Media.VisualTreeHelper.GetParent(r)).Y : 0;
        Assert.Equal("左ab右cxy", Rows(w));
        w.UpdateLayout();
        w.DragTo(Row("x"), Y(Row("c")) - 10, home: true); // 拖到借来的 c 前面
        idle();
        Assert.Equal("左ab右xcy", Rows(w));
        Assert.Equal("ab|xcy", Visible(bar));
    });

    /// <summary>列表里往下拖，经过空位时还在这一侧，过了标题才换。</summary>
    [Fact]
    public void DraggingPastEmptySlotsStaysOnTheSide() => WithSettings(Bar("ab", "x"), null, w =>
    {
        w.ShowPlaces([], [], 3, 2);
        w.UpdateLayout();
        Assert.Equal([5, 3], w.Shown.Items.OfType<SettingsWindow.Side>().Select(s => s.Count));
        Assert.Equal(["1", "2", "3", "4", "5", "1", "2", "3"], w.Shown.Items.OfType<SettingsWindow.Slot>().Select(s => s.Number));
        var changes = 0;
        w.Preview += _ => changes++;
        var b = w.Shown.Items.OfType<SettingsWindow.Row>().ElementAt(1);
        w.DragTo(b, 12 + 48 * 4.5, home: false);
        Assert.Equal("左ab右x", Rows(w));
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal(0, changes); // 没换位置就不算改动
        w.DragTo(w.Shown.Items.OfType<SettingsWindow.Row>().First(), 12 + 48 * 4.5, home: false);
        Assert.Equal("左ba右x", Rows(w));
    });

    /// <summary>空位数变了不是用户的改动，不能触发保存。</summary>
    [Fact]
    public void EmptySlotCountIsNotAChange() => WithSettings(Bar("a", ""), null, w =>
    {
        new Config { Items = [new() { Id = "old" }] }.Save();
        w.ShowPlaces([], [], 3, 2);
        w.ShowPlaces([], [], 1, 4);
        Assert.Equal(1, w.Shown.Items.OfType<SettingsWindow.Empty>().Count(e => !e.Right));
        w.Close();
        Assert.Equal(["old"], Config.Load().Items.Select(i => i.Id));
    });

    [Fact]
    public void PickerListsOnlyWhatIsNotShown() => WithSettings(Bar("a", ""), null, w =>
    {
        w.ShowEntities([new("@a", "a", "1", ""), new("@b", "b", "1", ""), new("@c", "c", "1", "")]);
        w.ShowPlaces([], [], 2, 0);
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle); // 等这一页加载完
        w.Picker.StaysOpen = true; // 测试窗口没有焦点，否则一打开就自己关了
        w.Picker.Child.Visibility = System.Windows.Visibility.Collapsed; // 弹出层会被系统挪回屏幕里，别闪到用户眼前
        Click(FindAll<System.Windows.Controls.Button>(w.Shown).First(b => b.DataContext is SettingsWindow.Empty));
        string Listed() => string.Concat(w.Picks.Items.Cast<object>().Select(p => p is SettingsWindow.Choice c ? c.Name : "#"));
        Assert.True(w.Picker.IsOpen);
        Assert.Equal("#bc", Listed());
        w.PickerSearch.Text = "@c";
        Assert.Equal("#c", Listed());
        void Press(System.Windows.Input.Key key) => w.PickerSearch.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            System.Windows.PresentationSource.FromVisual(w)!, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        Press(System.Windows.Input.Key.Enter);
        Assert.False(w.Picker.IsOpen);
        Assert.Equal("左ac右", Rows(w));

        w.UpdateLayout();
        Click(FindAll<System.Windows.Controls.Button>(w.Shown).First(b => b.DataContext is SettingsWindow.Row { Label: "a" } && Equals(b.Content, "\uE70D")));
        Assert.Equal("#b", Listed());
        Press(System.Windows.Input.Key.Down);
        Press(System.Windows.Input.Key.Enter);
        Assert.Equal("左bc右", Rows(w));
    });

    /// <summary>和系统设置一样没有“保存”按钮，改完关掉窗口就要留下来。</summary>
    [Fact]
    public void ChangesAreSavedWithoutAButton()
    {
        new Config { Items = [new() { Id = "old" }] }.Save();
        WithSettings(Bar("ab", ""), null, w =>
        {
            w.Close();
            Assert.Equal(["old"], Config.Load().Items.Select(i => i.Id)); // 只是打开看看，不写文件
        });
        WithSettings(Bar("ab", ""), null, w =>
        {
            w.SetOrder(Bar("b", "a").Items);
            w.LabelSize.Value = 9;
            w.Close();
            Assert.Equal(["@b", "@a>"], Config.Load().Items.Select(i => i.Id + (i.Right ? ">" : "")));
            Assert.Equal(9, Config.Load().Look.LabelSize);
        });
    }

    [Fact]
    public Task FailedConnectKeepsTheWorkingAddress() => ui.RunAsync(async () =>
    {
        var w = new SettingsWindow(new Config { HaUrl = "http://127.0.0.1:1", HaTokenEncrypted = "good", Items = [new() { Id = "@a" }] })
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        var last = new Config();
        w.Preview += c => last = c;
        try
        {
            w.Show();
            for (var i = 0; i < 100 && !w.Status.Text.StartsWith("连接失败"); i++) await Task.Delay(100);
            w.Url.Text = "not a url";
            w.Token.Password = "typo";
            w.Connect.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            for (var i = 0; i < 50 && !w.Status.Text.StartsWith("地址要以"); i++) await Task.Delay(100);
            Assert.StartsWith("地址要以", w.Status.Text);
            Assert.Equal("typo", w.Token.Password); // 留着让人接着改
            w.LabelSize.Value = 9;
            await w.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal(("http://127.0.0.1:1", "good"), (last.HaUrl, last.HaTokenEncrypted));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void SectionsExpandAndCollapse() => WithSettings(Bar("a", ""), null, w =>
    {
        w.ShowEntities([new("x", "x", "1", ""), new("y", "y", "1", "")]);
        string Listed() => string.Concat(w.Choices.Items.Cast<object>().Select(r => r is SettingsWindow.Choice c ? c.Name : "#"));
        var section = w.Choices.Items.OfType<SettingsWindow.Section>().Single();
        Assert.Equal("#", Listed());
        section.Expanded = true;
        Assert.Equal("#xy", Listed());
        w.Search.Text = "y";
        Assert.Equal("#y", Listed());
        w.Search.Text = "";
        Assert.Equal("#xy", Listed()); // 搜完还是原来的样子
        w.Choices.Items.OfType<SettingsWindow.Section>().Single().Expanded = false;
        Assert.Equal("#", Listed());
        w.Search.Text = "y"; // 收起来的分类也搜得到
        Assert.Equal("#y", Listed());
    });

    static SettingsWindow Offscreen(Config config) => new(config)
    {
        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
        Left = -20000, ShowActivated = false, ShowInTaskbar = false,
    };

    /// <summary>自动保存时文件可能正被杀毒、同步之类的程序占着。不能崩溃，等它放开后要存上。</summary>
    [Fact]
    public Task SavingWaitsForALockedFile() => ui.RunAsync(async () =>
    {
        new Config { Items = [new() { Id = "old" }] }.Save();
        var w = Offscreen(Bar("ab", ""));
        try
        {
            w.Show();
            await Task.Delay(300);
            var locked = new FileStream(Config.DefaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () => { await Task.Delay(1500); locked.Dispose(); });
            w.SetOrder(Bar("b", "a").Items);
            await release;
            for (var i = 0; i < 30 && Config.Load().Items.Count != 2; i++) await Task.Delay(100);
            Assert.Equal(["@b", "@a"], Config.Load().Items.Select(i => i.Id));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void ClosingWithALockedFileDoesNotCrash() => WithSettings(Bar("ab", ""), null, w =>
    {
        new Config { Items = [new() { Id = "old" }] }.Save();
        using var locked = new FileStream(Config.DefaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        w.SetOrder(Bar("b", "a").Items);
        w.Close();
    });

    /// <summary>加载完字体列表会选中当前字体，这不是用户的改动。</summary>
    [Fact]
    public Task OpeningWithoutChangesDoesNotSave() => ui.RunAsync(async () =>
    {
        new Config { Items = [new() { Id = "old" }] }.Save();
        var w = Offscreen(Bar("ab", ""));
        w.Show();
        for (var i = 0; i < 100 && w.FontBox.ItemsSource is null; i++) await Task.Delay(100);
        Assert.NotNull(w.FontBox.SelectedItem);
        await Task.Delay(100);
        w.Close();
        Assert.Equal(["old"], Config.Load().Items.Select(i => i.Id));
    });

    [Fact]
    public void HalfTypedColorKeepsTheOldOne() => WithSettings(new Config { Items = [new() { Id = "@a" }], Look = new() { ValueColor = "#30A46C" } }, null, w =>
    {
        var last = new Config();
        w.Preview += c => last = c;
        string Typed(string text)
        {
            w.ValueColor.Text = text;
            w.LabelSize.Value = w.LabelSize.Value == 9 ? 10 : 9; // 别的改动不能把半截颜色带出去
            w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            return last.Look.ValueColor;
        }
        Assert.Equal("#30A46C", Typed("#30A46"));
        Assert.Equal("#30A46D", Typed("#30A46D"));
        Assert.Equal("", Typed("")); // 清空才是“自动”
    });

    [Fact]
    public void TurningOffAndOnAgainKeepsNameAndPlace() => WithSettings(new Config
    {
        Items = [new() { Id = "@a", Label = "a" }, new() { Id = "@x", Label = "x", Right = true }, new() { Id = "@y", Label = "Y", Right = true }, new() { Id = "@z", Label = "z", Right = true }],
    }, null, w =>
    {
        w.ShowEntities([new("@y", "原名", "1", "")]);
        var y = Choice(w, "@y");
        y.Selected = false;
        Assert.Equal("左a右xz", Rows(w));
        y.Selected = true;
        Assert.Equal("左a右xYz", Rows(w));
    });

    /// <summary>点了“连接”没等结果就关窗，填的令牌不能丢（Home Assistant 里只显示一次）。</summary>
    [Fact]
    public Task ClosingWhileConnectingStillSaves() => ui.RunAsync(async () =>
    {
        using var server = HomeAssistantTests.Listen(out var url);
        _ = Task.Run(async () =>
        {
            var ctx = await server.GetContextAsync();
            await Task.Delay(500);
            ctx.Response.Close(Encoding.UTF8.GetBytes("[]"), false);
        });
        new Config { Items = [new() { Id = "old" }] }.Save();
        var w = Offscreen(Bar("a", ""));
        var closed = false;
        w.Closed += (_, _) => closed = true;
        w.Show();
        w.Url.Text = url;
        w.Token.Password = "good";
        w.Connect.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        w.Close();
        Assert.False(w.IsVisible);
        for (var i = 0; i < 50 && !closed; i++) await Task.Delay(100);
        for (var i = 0; i < 10 && Config.Load().HaUrl == ""; i++) await Task.Delay(100);
        Assert.True(closed);
        Assert.Equal((url, "good"), (Config.Load().HaUrl, Config.Load().GetToken()));
    });

    /// <summary>改名时右键要能粘贴，不能弹出这一行的菜单。</summary>
    [Fact]
    public void RightClickWhileRenamingKeepsEditing() => WithSettings(Bar("a", ""), null, w =>
    {
        var row = w.Shown.Items.OfType<SettingsWindow.Row>().Single();
        row.Editing = true;
        w.UpdateLayout();
        var box = FindAll<System.Windows.Controls.TextBox>(w.Shown).First();
        var card = FindAll<System.Windows.Controls.Border>(w.Shown).First(b => b.DataContext == row && b.Name == "Box");
        box.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right) { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });
        Assert.Null(card.ContextMenu);
        box.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, 0, box, new System.Windows.Controls.ContextMenu()) { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
        Assert.True(row.Editing);
    });

    /// <summary>讲述人用它读每一行，否则读出来是类名。</summary>
    [Fact]
    public void RowsHaveReadableNames() => WithSettings(Bar("a", ""), null, w =>
    {
        Assert.Equal(["左侧", "a", "右侧"], w.Shown.Items.Cast<object>().Select(r => r.ToString()));
        w.ShowEntities([new("x", "手机电量", "1", "")]);
        Assert.Equal("手机电量", Choice(w, "x").ToString());
        Assert.Equal("Home Assistant", w.Choices.Items[0].ToString());
        w.ShowEntities([new("sensor.a", "a", "1", ""), new("switch.z", "z", "on", "")]);
        Assert.Equal(["Home Assistant 开关", "Home Assistant"], w.Choices.Items.OfType<SettingsWindow.Section>().Select(s => s.Name)); // 开关单独一组，排前面
    });

    /// <summary>“内容”页右边的开关管显不显示，旁边不能再写着设备自己的“开”。</summary>
    [Fact]
    public void ContentPageDoesNotShowSwitchState() => WithSettings(Bar("a", ""), null, w =>
    {
        w.ShowEntities([new("light.a", "灯", "on", ""), new("sensor.b", "温度", "21", "°C")]);
        Assert.Equal(("开", ""), (Choice(w, "light.a").Value, Choice(w, "light.a").Current));
        Assert.Equal("21°C", Choice(w, "sensor.b").Current);
    });

    /// <summary>每一页里的东西都要在辅助功能树上，否则讲述人只读得到左边的页名。</summary>
    [Theory]
    [InlineData(0, "Choices")]
    [InlineData(1, "Clear")]
    [InlineData(2, "ValueSize")]
    [InlineData(3, "Connect")]
    public void PagesAreVisibleToScreenReaders(int page, string id) => WithSettings(Bar("a", ""), null, w =>
    {
        w.Tabs.SelectedIndex = page;
        w.UpdateLayout();
        static IEnumerable<string> Ids(System.Windows.Automation.Peers.AutomationPeer peer) =>
            (peer.GetChildren() ?? []).SelectMany(Ids).Prepend(peer.GetAutomationId());
        Assert.Contains(id, Ids(System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(w)));
    });

    [Theory]
    [InlineData("CPU", "CPU 温度", "温度")]
    [InlineData("显卡", "显卡功耗", "功耗")]
    [InlineData("显卡", "显存已用", "显存已用")]
    [InlineData("硬盘", "硬盘 1 温度", "硬盘 1 温度")]
    [InlineData("时间", "时间", "时间")]
    public void NameIsShortenedInsideItsSection(string group, string name, string title) =>
        Assert.Equal(title, new SettingsWindow.Choice(null!, "", group, name, "", "").Title);

    /// <summary>HA 常有上千个实体；只能画出看得见的那几行，否则每次搜索都要卡几秒。</summary>
    [Fact]
    public void LongEntityListOnlyDrawsVisibleRows() => WithSettings((w, _) =>
    {
        w.ShowEntities(Enumerable.Range(0, 1500).Select(i => new Entity($"sensor.x{i}", $"实体 {i}", "1", "%")));
        w.Tabs.SelectedIndex = 0;
        w.Choices.Items.OfType<SettingsWindow.Section>().Single(s => s.Name == "Home Assistant").Expanded = true;
        w.UpdateLayout();
        Assert.InRange(FindAll<System.Windows.Controls.ListBoxItem>(w.Choices).Count(), 5, 100);
    });

    [Fact]
    public void ReorderingOnTheBarUpdatesTheList() => ui.Run(() =>
    {
        var w = new SettingsWindow(new Config { Items = [new() { Id = "a" }, new() { Id = "b" }, new() { Id = "c" }] });
        w.SetOrder([new() { Id = "c" }, new() { Id = "a" }, new() { Id = "b" }]);
        Assert.Equal(["c", "a", "b"], w.Shown.Items.OfType<SettingsWindow.Row>().Select(r => r.Item.Id));
    });

    /// <summary>拖到一半配置换了（例如在设置窗口里改了一项），就放弃这次拖动，不能把半途的顺序写进配置。</summary>
    [Fact]
    public void ChangeWhileDraggingDropsTheDrag() => WithBar((bar, saved) =>
    {
        saved.Save();
        bar.Apply(new Config { Items = [new() { Id = "@a", Label = "别的名称" }, new() { Id = "@b" }] });
        bar._panel.UpdateLayout();
        Press((System.Windows.UIElement)bar._panel.Children[0]);
        Assert.True(bar._panel.IsMouseCaptured);
        bar._dragMoved = true;

        bar.Apply(saved);

        Assert.False(bar._panel.IsMouseCaptured);
        Assert.Equal(["@a"], saved.Items.Select(i => i.Id));
        Assert.Equal("A", Assert.Single(Config.Load().Items).Label);
    });

    static void Press(System.Windows.UIElement cell) => cell.RaiseEvent(
        new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent });

    static Config Bar(string left, string right) => new()
    {
        Items = [.. left.Select(c => new Item { Id = $"@{c}", Label = $"{c}" }), .. right.Select(c => new Item { Id = $"@{c}", Label = $"{c}", Right = true })],
    };

    /// <summary>单个字母的格子都是最小宽度 40。返回各侧看得见的格子。</summary>
    static string Visible(BarWindow bar)
    {
        bar._panel.UpdateLayout();
        string Side(bool right) => string.Concat(bar._panel.Visible(right).Select(c => c.Item.Label));
        return $"{Side(false)}|{Side(true)}";
    }

    [Fact]
    public void SidesAreLaidOutSeparately() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("abc", "xyz"));
        Assert.Equal("ab|xy", Visible(bar)); // 各放得下两格
        double X(int i) => bar._panel.Children[i].TranslatePoint(default, bar._panel).X;
        Assert.Equal([0, 40, bar._panel.ActualWidth - 80, bar._panel.ActualWidth - 40], [X(0), X(1), X(3), X(4)]);
        // 中间是任务栏图标，不能挡鼠标
        Assert.NotNull(bar._panel.InputHitTest(new(20, 20)));
        Assert.Null(bar._panel.InputHitTest(new(bar._panel.ActualWidth / 2, 20)));
        Assert.NotNull(bar._panel.InputHitTest(new(bar._panel.ActualWidth - 20, 20)));
    });

    [Fact]
    public void DraggingToTheOtherSideIsSaved() => WithBar((bar, saved) =>
    {
        bar.Apply(Bar("ab", "xy"));
        bar._panel.UpdateLayout();
        var a = (BarWindow.Cell)bar._panel.Children[0];
        Press(a);
        bar._dragMoved = true;
        bar.DragTo(a, bar._panel.ActualWidth - 1);
        Assert.Equal("b|xya", Visible(bar));
        bar.DragTo(a, bar._panel.ActualWidth - 119);
        Assert.Equal("b|axy", Visible(bar));
        bar._panel.ReleaseMouseCapture();
        Assert.Equal(["@b", "@a>", "@x>", "@y>"], Config.Load().Items.Select(i => i.Id + (i.Right ? ">" : "")));

        bar.DragTo(a, 1);
        Assert.Equal("ab|xy", Visible(bar));
    });

    /// <summary>用户反馈：字号一调大，左侧排不下的几项就消失了，而右侧还空着。</summary>
    [Fact]
    public void LargerFontBorrowsTheOtherSideInsteadOfHiding() => WithBar((bar, _) =>
    {
        Config Sized(double label, double value) => new() { Items = Bar("abc", "x").Items, Look = new() { LabelSize = label, ValueSize = value } };
        foreach (var id in new[] { "@a", "@b", "@c", "@x" }) bar.SetText(id, "192.168.10.16");
        bar.Apply(Sized(8, 9));
        bar._panel.UpdateLayout();
        var room = bar._panel.Children.Cast<BarWindow.Cell>().Take(3).Sum(c => c.DesiredSize.Width) + 5;
        bar._panel.SetRoom(room, 1000);
        bar.Apply(Sized(8, 9));
        Assert.Equal("abc|x", Visible(bar));

        bar.Apply(Sized(14, 20));
        Assert.Equal("a|bcx", Visible(bar)); // 借来的排在右侧自己的前面，读起来顺序不变
        Assert.Equal([false, false, false, true], bar._panel.Children.Cast<BarWindow.Cell>().Select(c => c.Right)); // 只是借，设置里还在左侧

        bar.Apply(Sized(8, 9));
        Assert.Equal("abc|x", Visible(bar));
    });

    [Fact]
    public void RightSideBorrowsTheLeft() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("a", "xyz"));
        Assert.Equal("az|xy", Visible(bar));
        bar._panel.SetRoom(100, 60);
        Assert.Equal("ay|x", Visible(bar)); // 两侧都满了才隐藏
    });

    /// <summary>数值宽度一直在小幅变化，借出去的格子不能跟着来回跳。</summary>
    [Fact]
    public void BorrowedCellsDoNotJumpBackAndForth() => WithBar((bar, _) =>
    {
        bar.Apply(Bar("abc", "x"));
        bar._panel.SetRoom(119, 300);
        Assert.Equal("ab|cx", Visible(bar));
        bar._panel.SetRoom(125, 300);
        Assert.Equal("ab|cx", Visible(bar));
        bar._panel.SetRoom(150, 300);
        Assert.Equal("abc|x", Visible(bar));
    });

    [Fact]
    public void AddingMayNotPushOutBorrowedCells() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("abc", "x")); // c 借在右侧，两侧都满了
        Assert.Equal("ab|cx", Visible(bar));
        Assert.False(bar.Fits(new() { Id = "@new", Label = "n" }, "1", false));
        Assert.False(bar.Fits(new() { Id = "@new", Label = "n" }, "1", true));
        Assert.Equal("ab|cx", Visible(bar));
    });

    /// <summary>在任务栏上拖一格借来的，就让它在那一侧住下；拖回满了的那一侧则不行。</summary>
    [Fact]
    public void DraggingABorrowedCellMakesItStay() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 200);
        bar.Apply(Bar("abc", "xy"));
        Assert.Equal("ab|cxy", Visible(bar));
        var c = (BarWindow.Cell)bar._panel.Children[2];
        Press(c);
        bar.DragTo(c, 1);
        Assert.Equal("ab|cxy", Visible(bar));
        bar.DragTo(c, bar._panel.ActualWidth - 1);
        Assert.Equal("ab|xyc", Visible(bar));
        Assert.True(c.Right);
    });

    /// <summary>右侧有借来的格子时，拖动排序的位置要算对。</summary>
    [Fact]
    public void ReorderingBesideBorrowedCells() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 200);
        bar.Apply(Bar("abc", "xy"));
        bar._panel.UpdateLayout();
        var y = (BarWindow.Cell)bar._panel.Children[4];
        Press(y);
        bar.DragTo(y, bar._panel.ActualWidth - 60);
        Assert.Equal("ab|cyx", Visible(bar));
        bar.DragTo(y, bar._panel.ActualWidth - 1);
        Assert.Equal("ab|cxy", Visible(bar));
    });

    [Fact]
    public void LongIpIsNotCutAtTheLargestSize() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(1000, 1000);
        bar.Apply(new Config { Items = [new() { Id = "@a", Label = "公网 IP" }], Look = new() { LabelSize = 14, ValueSize = 20 } });
        bar.SetText("@a", "208.206.208.206");
        bar._panel.UpdateLayout();
        var cell = (BarWindow.Cell)bar._panel.Children[0];
        var text = (System.Windows.Controls.TextBlock)((System.Windows.Controls.StackPanel)cell.Child).Children[1];
        var full = new System.Windows.Controls.TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight };
        full.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(text.ActualWidth >= full.DesiredSize.Width - 1, $"{text.ActualWidth} < {full.DesiredSize.Width}");
    });

    /// <summary>随便怎么放：不越界盖住图标，不丢格子，还有空位就不隐藏；勾选时说放得下的，加上后真的放得下。</summary>
    [Fact]
    public void RandomLayoutsAreAlwaysValid() => WithBar((bar, _) =>
    {
        var random = new Random(1);
        for (var round = 0; round < 300; round++)
        {
            double[] room = [random.Next(0, 500), random.Next(0, 500)];
            bar._panel.SetRoom(room[0], room[1]);
            var config = new Config { Items = [.. Enumerable.Range(0, random.Next(1, 12)).Select(i => new Item { Id = $"@{i}", Label = new string('w', random.Next(1, 16)), Right = random.Next(2) == 1 })] };
            bar.Apply(config);
            Check();
            bar._panel.SetRoom(room[0] = random.Next(0, 500), room[1] = random.Next(0, 500)); // 借出去的格子还在，再排一次
            Check();

            var item = new Item { Id = "@new", Label = new string('w', random.Next(1, 16)), Right = random.Next(2) == 1 };
            bar.Apply(config);
            Check();
            var hidden = bar._panel.Hidden.Count;
            if (!bar.Fits(item, "1", item.Right)) continue;
            bar.Apply(new Config { Items = [.. config.Items, item] });
            Check();
            Assert.Equal(hidden, bar._panel.Hidden.Count);
            Assert.Contains(bar._panel.Visible(item.Right), c => c.Item.Id == "@new");

            void Check()
            {
                bar._panel.UpdateLayout();
                double Used(bool right) => bar._panel.Visible(right).Sum(c => c.DesiredSize.Width);
                Assert.InRange(Used(false), 0, room[0] + 0.51);
                Assert.InRange(Used(true), 0, room[1] + 0.51);
                Assert.Equal(bar._panel.Children.Count, bar._panel.Visible(false).Concat(bar._panel.Visible(true)).Concat(bar._panel.Hidden).Distinct().Count());
                // 24 是借出去的格子要多留的余量
                Assert.All(bar._panel.Hidden, c => Assert.True(c.DesiredSize.Width > Math.Max(room[0] - Used(false), room[1] - Used(true)) - 24));
            }
        }
    });

    /// <summary>借来的格子被拖到那一侧住下后，设置里的“暂放”要跟着消失。</summary>
    [Fact]
    public void SettingsForgetsTheBorrowedMarkAfterDragging() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 200);
        var config = Bar("abc", "xy");
        bar.Apply(config);
        var w = new SettingsWindow(config) { WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            w.Show();
            bar._settings = w;
            void Idle() => w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            string Marks() => string.Concat(w.Shown.Items.OfType<SettingsWindow.Row>().Where(r => r.Borrowed).Select(r => r.Item.Label));
            bar._panel.SetRoom(101, 200);
            bar._panel.SetRoom(300, 300);
            Idle();
            bar._panel.SetRoom(100, 200);
            Idle();
            Assert.Equal("c", Marks());
            var c = (BarWindow.Cell)bar._panel.Children[2];
            Press(c);
            bar.DragTo(c, bar._panel.ActualWidth - 1);
            Idle();
            Assert.Equal("ab|xyc", Visible(bar));
            Assert.Equal("", Marks());
        }
        finally { bar._settings = null; w.Close(); }
    });

    [Fact]
    public void DraggingToAFullSideStays() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("ab", "xy"));
        bar._panel.UpdateLayout();
        bar.DragTo((BarWindow.Cell)bar._panel.Children[0], bar._panel.ActualWidth - 1);
        Assert.Equal("ba|xy", Visible(bar));
    });

    /// <summary>原来那一侧有放不下的格子时，拖走一格它们会立刻补上空位；手滑过了中线也要能拖回去。</summary>
    [Fact]
    public void DraggedCellCanAlwaysReturnHome() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("abc", ""));
        bar._panel.UpdateLayout();
        var a = (BarWindow.Cell)bar._panel.Children[0];
        Press(a);
        bar.DragTo(a, bar._panel.ActualWidth - 1);
        Assert.Equal("bc|a", Visible(bar));
        bar.DragTo(a, 1);
        Assert.Equal("ab|c", Visible(bar));
    });

    [Fact]
    public void DraggedRowCanAlwaysReturnHome() => WithSettings(Bar("ab", ""), (_, _, right) => right, w =>
    {
        var a = w.Shown.Items.OfType<SettingsWindow.Row>().First();
        w.DragTo(a, 9999, home: false);
        Assert.Equal("左b右a", Rows(w));
        w.DragTo(a, -10, home: false);
        Assert.Equal("左ab右", Rows(w));
    });

    /// <summary>公网 IP 勾选前不会去读，不能按空白的宽度算，否则加上后数值一到就消失。</summary>
    [Fact]
    public void FitsUsesRealisticWidthForUnknownValues() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(170, 400);
        bar.Apply(Bar("ab", ""));
        Assert.False(bar.Fits(new Item { Id = "@ip_public", Label = "公网 IP" }, "", false));
        Assert.True(bar.Fits(new Item { Id = "@ip_public", Label = "公网 IP" }, "", true));

        bar.SetText("@known", "198.51.100.105"); // 之前显示过
        Assert.False(bar.Fits(new Item { Id = "@known", Label = "k" }, "", false));
    });

    [Fact]
    public void NothingFitsWhenTheTaskbarIsFull() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(0, 0);
        Assert.False(bar.Fits(new Item { Id = "@new", Label = "n" }, "1", false));
        Assert.False(bar.Fits(new Item { Id = "@new", Label = "n" }, "1", true));
    });

    /// <summary>还没量到空位时不能拦，也不能说都放不下。</summary>
    [Fact]
    public void BeforeMeasuringEverythingFits() => ui.Run(() =>
    {
        var (bar, content) = Detached(new Config());
        var host = new System.Windows.Window { Content = content, Left = -20000, ShowActivated = false, ShowInTaskbar = false, Width = 600, Height = 80 };
        try
        {
            host.Show();
            bar.Apply(Bar("ab", "x"));
            Assert.Equal("ab|x", Visible(bar));
            Assert.True(bar.Fits(new Item { Id = "@new", Label = "n" }, "1", false));
        }
        finally { host.Close(); }
    });

    [Fact]
    public void ForbiddenCursorDoesNotStick() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("ab", "xy"));
        bar._panel.UpdateLayout();
        var a = (BarWindow.Cell)bar._panel.Children[0];
        Press(a);
        bar.DragTo(a, bar._panel.ActualWidth - 1);
        Assert.Equal(System.Windows.Input.Cursors.No, bar._panel.Cursor);
        bar.Apply(Bar("ab", "xy")); // 拖到一半，例如 Home Assistant 刚连上而刷新
        Assert.Null(bar._panel.Cursor);
    });

    /// <summary>数值变宽把格子挤掉后，设置窗口要自己更新，不能等下一次别的数值变化。</summary>
    [Fact]
    public void SettingsLearnsAboutHiddenCellsRightAway() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 0);
        var config = Bar("ab", "");
        bar.Apply(config);
        var w = new SettingsWindow(config) { WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            w.Show();
            bar._settings = w;
            void Idle() => w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle); // 比通知的优先级低，等它先跑完
            Idle();
            Assert.Equal("", w.Tabs.Tag);
            bar.SetText("@a", "1234567");
            Idle();
            Assert.Equal("1 项放不下", w.Tabs.Tag);
            bar._panel.SetRoom(300, 0);
            Idle();
            Assert.Equal("", w.Tabs.Tag);
        }
        finally { bar._settings = null; w.Close(); }
    });

    [Fact]
    public void RefusalNoticeGoesAwayAfterASuccessfulTick()
    {
        var full = true;
        WithSettings(Bar("a", ""), (_, _, _) => !full, w =>
        {
            w.ShowEntities([new("x", "x", "1", "")]);
            var x = Choice(w, "x");
            x.Selected = true;
            Assert.True(x.Refused);
            full = false;
            x.Selected = true;
            Assert.Equal("左ax右", Rows(w));
            Assert.Equal((false, "x"), (x.Refused, x.Line)); // 变回平时的说明（实体的 Id）
        });
    }

    [Fact]
    public void FitsChecksTheRequestedSide() => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(100, 100);
        bar.Apply(Bar("ab", "x"));
        var item = new Item { Id = "@new", Label = "n" };
        Assert.False(bar.Fits(item, "1", false));
        Assert.True(bar.Fits(item, "1", true));
        Assert.False(bar.Fits(item, "一个特别长的数值", true));
        Assert.Equal("ab|x", Visible(bar)); // 只是量一下，不留下痕迹
    });

    static string Rows(SettingsWindow w) => string.Concat(w.Shown.Items.Cast<object>().Select(r => r switch { SettingsWindow.Row i => i.Label, SettingsWindow.Side side => side.Name[..1], _ => "" }));

    /// <summary>满了还能继续加、又没有提示，是用户反馈的问题。</summary>
    [Fact]
    public void TickingWhenFullIsRefusedWithANotice() => WithSettings(new Config { Items = [new() { Id = "a", Label = "a" }] }, (item, _, right) => item.Label == "x" || (item.Label == "y" && right), w =>
    {
        w.ShowEntities([new("x", "x", "1", ""), new("y", "y", "1", ""), new("z", "z", "1", "")]);
        w.Search.Text = "Home Assistant"; // 展开
        w.Tabs.SelectedIndex = 0;
        w.UpdateLayout();
        System.Windows.Controls.CheckBox Box(string id)
        {
            w.UpdateLayout();
            return FindAll<System.Windows.Controls.CheckBox>(w.Choices).Single(c => ((SettingsWindow.Choice)c.DataContext).Id == id);
        }

        Box("x").IsChecked = true;
        Assert.Equal("左ax右", Rows(w));
        Assert.Equal("x", Choice(w, "x").Line); // 平时的说明

        Box("y").IsChecked = true;
        Assert.Equal("左ax右y", Rows(w));
        Assert.Equal((false, "左侧满了，已放到右侧"), (Choice(w, "y").Refused, Choice(w, "y").Line));

        Box("z").IsChecked = true;
        Assert.Equal("左ax右y", Rows(w));
        Assert.False(Box("z").IsChecked);
        Assert.Equal((true, "放不下了，请先关掉一项或调小字号"), (Choice(w, "z").Refused, Choice(w, "z").Line));
        Assert.Equal("y", Choice(w, "y").Line); // 上一条已经收起来了
    });

    static SettingsWindow.Choice Choice(SettingsWindow w, string id)
    {
        w.Search.Text = "Home Assistant";
        return w.Choices.Items.OfType<SettingsWindow.Choice>().Single(c => c.Id == id);
    }

    [Fact]
    public void HiddenItemsAreMarkedAndCounted() => WithSettings(Bar("ab", "x"), null, w =>
    {
        w.Tabs.SelectedIndex = 0; // 不在“位置”页时也要记住
        w.ShowPlaces(["@b"], ["@x"], 0, 0);
        Assert.Equal("1 项放不下", w.Tabs.Tag);
        Assert.Equal(["@b"], w.Shown.Items.OfType<SettingsWindow.Row>().Where(r => r.Hidden).Select(r => r.Item.Id));
        Assert.Equal(["@x"], w.Shown.Items.OfType<SettingsWindow.Row>().Where(r => r.Borrowed).Select(r => r.Item.Id));
        w.Tabs.SelectedIndex = 1;
        w.UpdateLayout();
        Assert.Equal(["", "暂放", "放不下"], FindAll<System.Windows.Controls.TextBlock>(w.Shown).Where(t => t.Name == "Place").Select(t => t.Text));
        w.ShowPlaces([], [], 0, 0);
        Assert.Equal("", w.Tabs.Tag);
        Assert.DoesNotContain(w.Shown.Items.OfType<SettingsWindow.Row>(), r => r.Hidden);
    });

    [Fact]
    public void DraggingRowsAcrossTheHeaderChangesSide()
    {
        var full = false;
        WithSettings(Bar("ab", "xy"), (_, _, _) => !full, w =>
        {
            var preview = new Config();
            w.Preview += c => preview = c;
            SettingsWindow.Row Row(string label) => w.Shown.Items.OfType<SettingsWindow.Row>().Single(i => i.Label == label);
            bool Full(int side) => w.Shown.Items.OfType<SettingsWindow.Side>().ElementAt(side).Full;
            double Y(int index) => ((System.Windows.FrameworkElement)w.Shown.ItemContainerGenerator.ContainerFromIndex(index)) is var r
                ? r.TranslatePoint(new(0, r.ActualHeight / 2), (System.Windows.UIElement)System.Windows.Media.VisualTreeHelper.GetParent(r)).Y : 0;

            w.DragTo(Row("a"), 9999, home: false);
            Assert.Equal("左b右xya", Rows(w));
            w.DragTo(Row("a"), -10, home: false); // 不能拖到“左侧”标题上面
            Assert.Equal("左ab右xy", Rows(w));

            full = true;
            w.DragTo(Row("a"), 9999, home: false);
            Assert.Equal("左ba右xy", Rows(w));
            Assert.Equal((false, true), (Full(0), Full(1)));
            w.DragTo(Row("y"), -10, home: true);
            Assert.Equal("左ba右yx", Rows(w));
            w.DragTo(Row("y"), Y(3), home: true); // 正好落在“右侧”标题上也算跨过去
            Assert.Equal("左ba右yx", Rows(w));
            Assert.Equal((true, false), (Full(0), Full(1)));
        });
    }

    [Fact]
    public void DraggingOnTheBarUpdatesSides() => WithSettings(Bar("ab", "xy"), null, w =>
    {
        w.SetOrder(Bar("b", "xay").Items);
        Assert.Equal("左b右xay", Rows(w));
    });

    /// <summary>只宽不窄的话，歌名长过一次，末尾的格子就再也不出现了。</summary>
    [Fact]
    public void CellShrinksBackAfterAWhile() => WithBar((bar, _) =>
    {
        long now = 0;
        bar.Now = () => now;
        double Width() { bar._panel.UpdateLayout(); return ((System.Windows.FrameworkElement)bar._panel.Children[0]).ActualWidth; }

        bar.SetText("@a", "1");
        var narrow = Width();
        bar.SetText("@a", "一首名字特别特别长的歌");
        var wide = Width();
        Assert.True(wide > narrow + 50);

        now = 10_000;
        bar.SetText("@a", "1");
        Assert.Equal(wide, Width()); // 短时间内不变，免得后面的格子跟着晃

        for (; now < 200_000; now += 10_000) bar.SetText("@a", "1");
        Assert.Equal(narrow, Width());
    });

    static string TextOf(BarWindow bar) => ((System.Windows.Controls.TextBlock)((System.Windows.Controls.StackPanel)((BarWindow.Cell)bar._panel.Children[0]).Child).Children[1]).Text;

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    /// <summary>换上一个假的开关。读数每次都现读，动作由测试控制什么时候做完。</summary>
    Task WithSwitch(Func<Task<string?>> read, Func<bool, Task<Pressed>> click, Func<BarWindow, Task> check) => ui.RunAsync(async () =>
    {
        var (bar, _) = Detached(new Config());
        bar.Create = (id, _) => new(id, "", id, 3600, read, Click: click);
        bar.NoteShown = TimeSpan.FromMilliseconds(100);
        bar.DoubleClick = 0;
        bar.Apply(new Config { Items = [new() { Id = "@s", Label = "开关" }] });
        await Until(() => TextOf(bar) == "关");
        await check(bar);
        bar.Apply(new Config());
    });

    [Fact]
    public Task PressingSwitchesAndRereads()
    {
        var (on, clicks, go) = (false, 0, new TaskCompletionSource());
        return WithSwitch(() => Task.FromResult<string?>(on ? "开" : "关"), async _ => { clicks++; await go.Task; on = true; return Pressed.Done; }, async bar =>
        {
            bar.Press("@s");
            bar.Press("@s"); // 还没做完，连点不算
            await Until(() => clicks > 0);
            Assert.Equal("关", TextOf(bar)); // 没做完就不能显示成已经切换
            go.SetResult();
            await Until(() => TextOf(bar) == "开");
            Assert.Equal(1, clicks);
        });
    }

    [Fact]
    public Task FailedPressSaysSo() => WithSwitch(() => Task.FromResult<string?>("关"), _ => throw new InvalidOperationException(), async bar =>
    {
        bar.Press("@s");
        await Until(() => TextOf(bar) == "失败");
        await Until(() => TextOf(bar) == "关"); // 过一会儿变回真实状态
    });

    /// <summary>点之前就开始、点完才读回来的旧状态，不能把新状态盖掉。</summary>
    [Fact]
    public Task StaleReadDoesNotUndoThePress()
    {
        var (on, reads, slow) = (false, 0, new TaskCompletionSource());
        return WithSwitch(async () =>
        {
            var state = on ? "开" : "关";
            if (Interlocked.Increment(ref reads) == 2) await slow.Task;
            return state;
        }, _ => { on = true; return Task.FromResult(Pressed.Done); }, async bar =>
        {
            bar.Apply(new Config());
            bar.Apply(new Config { Items = [new() { Id = "@s", Label = "开关" }] }); // 重新开始读，这一次很慢
            await Until(() => reads == 2);
            bar.Press("@s");
            await Until(() => TextOf(bar) == "开");
            slow.SetResult();
            await Task.Delay(100);
            Assert.Equal("开", TextOf(bar));
        });
    }

    [Fact]
    public Task RiskyPressAsksFirst()
    {
        List<bool> clicks = [];
        return WithSwitch(() => Task.FromResult<string?>("关"), sure => { clicks.Add(sure); return Task.FromResult(sure ? Pressed.Sent : Pressed.Confirm); }, async bar =>
        {
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认");
            await Until(() => TextOf(bar) == "关"); // 等太久就算了
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认"); // 要重新问
            Assert.Equal([false, false], clicks);
            bar.Press("@s");
            await Until(() => TextOf(bar) == "完成");
            await Until(() => TextOf(bar) == "关");
            Assert.Equal([false, false, true], clicks);
            await Task.Delay(300);
            Assert.Equal("关", TextOf(bar));
        });
    }

    /// <summary>习惯双击的人，第二下不能算确认：还没来得及看到“确认”两个字。</summary>
    [Fact]
    public Task DoubleClickIsNotAConfirmation()
    {
        List<bool> clicks = [];
        return WithSwitch(() => Task.FromResult<string?>("关"), sure => { clicks.Add(sure); return Task.FromResult(sure ? Pressed.Done : Pressed.Confirm); }, async bar =>
        {
            long now = 0;
            bar.Now = () => now;
            bar.NoteShown = TimeSpan.FromSeconds(5);
            bar.DoubleClick = 500;
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认");
            now = 200;
            bar.Press("@s");
            await Task.Delay(100);
            Assert.Equal([false], clicks);
            now = 600;
            bar.Press("@s");
            await Until(() => clicks.Count == 2);
            Assert.True(clicks[1]);
        });
    }

    /// <summary>改了名字、字体后格子重画，上面已经没有“确认”了，再点就要重新问。</summary>
    [Fact]
    public Task RebuildingForgetsTheQuestion()
    {
        List<bool> clicks = [];
        return WithSwitch(() => Task.FromResult<string?>("关"), sure => { clicks.Add(sure); return Task.FromResult(sure ? Pressed.Done : Pressed.Confirm); }, async bar =>
        {
            bar.NoteShown = TimeSpan.FromSeconds(5);
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认");
            bar.Apply(new Config { Items = [new() { Id = "@s", Label = "改名" }] });
            Assert.Equal("关", TextOf(bar));
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认");
            Assert.Equal([false, false], clicks);
        });
    }

    [Fact]
    public Task RebuildingDuringAPressRecovers()
    {
        var (on, go) = (false, new TaskCompletionSource());
        return WithSwitch(() => Task.FromResult<string?>(on ? "开" : "关"), async _ => { await go.Task; on = true; return Pressed.Done; }, async bar =>
        {
            bar.Press("@s");
            bar.Apply(new Config());
            bar.Apply(new Config { Items = [new() { Id = "@s", Label = "改名" }] });
            await Task.Delay(100);
            go.SetResult();
            await Until(() => TextOf(bar) == "开");
            var cell = (BarWindow.Cell)bar._panel.Children[0];
            Assert.Equal((1.0, true), (cell.Child.Opacity, cell.On));
        });
    }

    /// <summary>确认后做得很慢时，第一下的倒计时到了不能放行，否则再点会又开一次。</summary>
    [Fact]
    public Task SlowConfirmedPressIsNotRepeated()
    {
        var (clicks, go) = (0, new TaskCompletionSource());
        return WithSwitch(() => Task.FromResult<string?>("关"), async sure => { clicks++; if (!sure) return Pressed.Confirm; await go.Task; return Pressed.Done; }, async bar =>
        {
            bar.Press("@s");
            await Until(() => TextOf(bar) == "确认");
            bar.Press("@s");
            await Until(() => clicks == 2);
            await Task.Delay(400);
            bar.Press("@s");
            await Task.Delay(100);
            Assert.Equal(2, clicks);
            go.SetResult();
            await Until(() => TextOf(bar) == "关");
        });
    }

    /// <summary>任务栏排满时，“确认”“失败”要是把格子撑宽，末尾的格子就会被挤没。</summary>
    [Fact]
    public Task NotesDoNotWidenTheCell() => WithSwitch(() => Task.FromResult<string?>("关"), _ => throw new InvalidOperationException(), async bar =>
    {
        bar.Apply(new Config { Items = [new() { Id = "@s", Label = "灯" }], Look = new() { ValueSize = 20 } });
        var cell = (BarWindow.Cell)bar._panel.Children[0];
        double Width() { cell.Measure(new(double.PositiveInfinity, 100)); return cell.DesiredSize.Width; }
        await Until(() => TextOf(bar) == "关");
        var before = Width();
        bar.Press("@s");
        await Until(() => TextOf(bar) == "失败");
        Assert.Equal(before, Width());
        Assert.True(before >= 16 + 2 * 20, $"{before}"); // 两个字放得下，不会变成“失…”
    });

    [Fact]
    public void OnlySwitchesLightUpWhenOn() => WithBar((bar, _) =>
    {
        bar.Apply(new Config { Items = [new() { Id = "switch.a", Label = "a" }, new() { Id = "sensor.b", Label = "b" }] });
        var cells = bar._panel.Children.Cast<BarWindow.Cell>().ToList();
        bar.SetText("switch.a", "开");
        bar.SetText("sensor.b", "开");
        Assert.Equal([true, false], cells.Select(c => c.On));
        bar.SetText("switch.a", "关");
        Assert.False(cells[0].On);
        bar.SetText("switch.a", "开");
        bar.Apply(new Config { Items = [new() { Id = "switch.a", Label = "改名" }] }); // 重建格子后底色还在
        Assert.True(((BarWindow.Cell)bar._panel.Children[0]).On);
        bar.Apply(new Config { Items = [new() { Id = "water_heater.x", Label = "热水器" }] });
        bar.SetText("water_heater.x", "eco"); // 热水器开着时，状态是加热方式
        Assert.True(((BarWindow.Cell)bar._panel.Children[0]).On);
    });

    [Fact]
    public void PressingPlainInformationDoesNothing() => WithBar((bar, _) =>
    {
        bar.SetText("@a", "1");
        bar.Press("@a");
        Assert.Equal("1", TextOf(bar));
    });

    /// <summary>右键后按 Alt+F4 会把窗口关掉，但程序还在，接着就崩溃。只能从菜单退出。</summary>
    [Fact]
    public void BarCannotBeClosedByKeyboard() => ui.Run(() =>
    {
        var bar = new BarWindow(new Config());
        var closed = false;
        bar.Closed += (_, _) => closed = true;
        bar.Close();
        Assert.False(closed);
    });

    static readonly List<object> Hooks = []; // 钩子一直都在，委托不能被回收

    /// <summary>右键任务栏图标时，任务栏先提到最前，前台变化的通知几十毫秒后才到，中间信息栏会闪一下。</summary>
    [Fact]
    public Task OrderChangeIsNoticedWithoutAForegroundChange() => ui.RunAsync(async () =>
    {
        var (below, above) = (Offscreen(), Offscreen());
        below.Show();
        above.Show();
        await Task.Delay(200);
        Assert.True(Native.IsAbove(Handle(above), Handle(below)));
        var noticed = false;
        Hooks.Add(Native.OnOrderChanged(() => noticed |= Native.IsAbove(Handle(below), Handle(above))));
        Native.SetWindowPos(Handle(below), Native.HWND_TOPMOST, -20000, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        await Task.Delay(300);
        below.Close();
        above.Close();
        Assert.True(noticed);
    });

    static System.Windows.Window Offscreen() => new()
    {
        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, WindowStyle = System.Windows.WindowStyle.None,
        Left = -20000, Width = 50, Height = 50, Topmost = true, ShowActivated = false, ShowInTaskbar = false,
    };
    static nint Handle(System.Windows.Window w) => new System.Windows.Interop.WindowInteropHelper(w).Handle;

    /// <summary>打开搜索或开始菜单时，系统会把任务栏提到更高的层级；信息栏不跟着上去，就被整条盖住。</summary>
    [Fact]
    public void BarRisesTogetherWithTheTaskbar() => ui.Run(() =>
    {
        var (tray, bar) = (Offscreen(), Offscreen());
        tray.Show();
        bar.Show();
        nint owner = 0;
        BarWindow.StickTo(Handle(tray), Handle(bar), ref owner, -20000, 0);
        Native.SetWindowPos(Handle(tray), Native.HWND_TOPMOST, -20000, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        var covered = Native.IsAbove(Handle(tray), Handle(bar)); // 立刻看，不等定时器和通知来补救
        bar.Close();
        tray.Close();
        Assert.False(covered);
    });

    /// <summary>开始菜单打开时系统会说信息栏没有主人，其实还有。那时再认一次会真的断开，从此盖在下面。换了任务栏才重新认。</summary>
    [Fact]
    public void OwnerIsSetOncePerTaskbar() => ui.Run(() =>
    {
        var (tray, restarted, bar) = (Offscreen(), Offscreen(), Offscreen());
        tray.Show();
        restarted.Show();
        bar.Show();
        nint owner = 0;
        BarWindow.StickTo(Handle(tray), Handle(bar), ref owner, -20000, 0);
        Native.SetOwner(Handle(bar), 0); // 装作系统说没有主人
        BarWindow.StickTo(Handle(tray), Handle(bar), ref owner, -20000, 0);
        var again = Native.OwnerOf(Handle(bar));
        BarWindow.StickTo(Handle(restarted), Handle(bar), ref owner, -20000, 0);
        var moved = Native.OwnerOf(Handle(bar)) == Handle(restarted);
        bar.Close();
        restarted.Close();
        tray.Close();
        Assert.Equal(0, again);
        Assert.True(moved);
    });

    /// <summary>输入队列连着的话，信息栏一卡住，任务栏就收不到点击。</summary>
    [Fact]
    public void TaskbarInputStaysIndependent()
    {
        using var other = new OtherUi();
        var tray = other.Run(() => { var w = Offscreen(); w.Show(); return Handle(w); });
        ui.Run(() =>
        {
            var bar = Offscreen();
            bar.Show();
            nint owner = 0;
            BarWindow.StickTo(tray, Handle(bar), ref owner, -20000, 0);
            var owned = Native.OwnerOf(Handle(bar)) == tray;
            var attached = Native.AttachThreadInput(Native.GetWindowThreadProcessId(Handle(bar), 0), Native.GetWindowThreadProcessId(tray, 0), false); // 还连着才拆得成
            bar.Close();
            Assert.True(owned);
            Assert.False(attached);
        });
    }

    [Fact]
    public async Task HungBarLetsGoOfTheTaskbar()
    {
        using var other = new OtherUi();
        var stuck = 0;
        _ = Task.Run(() => BarWindow.WatchHang(other.Dispatcher, () => Interlocked.Increment(ref stuck)));
        await Task.Delay(1800);
        Assert.Equal(0, stuck);
        var hang = other.Dispatcher.InvokeAsync(() => { Thread.Sleep(2200); return stuck; }).Task;
        Assert.Equal(1, await hang); // 还卡着的时候就已经脱离
        await Task.Delay(700);
        Assert.Equal(1, stuck);
    }

    /// <summary>另一个界面线程，冒充任务栏或卡住的信息栏。</summary>
    sealed class OtherUi : IDisposable
    {
        public System.Windows.Threading.Dispatcher Dispatcher { get; }
        public OtherUi()
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>();
            var thread = new Thread(() =>
            {
                ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher);
                System.Windows.Threading.Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Dispatcher = ready.Task.Result;
        }
        public T Run<T>(Func<T> action) => Dispatcher.Invoke(action);
        public void Dispose() => Dispatcher.InvokeShutdown();
    }

    /// <summary>退出时窗口先关，前台切换的回调随后还会来一次；那时再动窗口会让程序崩溃。</summary>
    [Fact]
    public void ForegroundChangeAfterExitIsHarmless() => ui.Run(() =>
    {
        var bar = new BarWindow(new Config());
        var closed = false;
        bar.Closed += (_, _) => closed = true;
        // Application.Shutdown 对每个窗口做的就是这一步；真的 Shutdown 会连测试一起结束
        typeof(System.Windows.Window).GetMethod("InternalClose", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(bar, [true, true]);
        Assert.True(closed);
        bar.Reposition();
    });

    /// <summary>打开设置时的自动连接只能用已保存的令牌，不能把正在输入的半截当成新令牌。</summary>
    [Fact]
    public Task AutomaticConnectLeavesTypedTokenAlone() => ui.RunAsync(async () =>
    {
        var w = new SettingsWindow(new Config { HaUrl = "http://127.0.0.1:1", Items = [new() { Id = "@a" }] })
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        try
        {
            w.Show();
            w.Token.Password = "HALF";
            for (var i = 0; i < 100 && !w.Status.Text.StartsWith("连接失败"); i++) await Task.Delay(100);
            Assert.StartsWith("连接失败", w.Status.Text);
            Assert.Equal("HALF", w.Token.Password);
        }
        finally { w.Close(); }
    });

    static (BarWindow Bar, object Content) Detached(Config config)
    {
        var bar = new BarWindow(config);
        var content = bar.Content;
        bar.Content = null;
        return (bar, content);
    }

    /// <summary>任务栏和设置窗口接在一起，和真的打开设置时一样。</summary>
    void WithBarAndSettings(Config config, double left, double right, Action<BarWindow, SettingsWindow, Action> check) => WithBar((bar, _) =>
    {
        bar._panel.SetRoom(left, right);
        bar.Apply(config);
        var w = new SettingsWindow(config) { Fits = bar.Fits, FitsAt = bar.FitsAt, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Preview += bar.Apply;
        void Idle() => w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        try
        {
            bar._settings = w;
            w.Show();
            w.Tabs.SelectedIndex = 1;
            bar._panel.SetRoom(left + 1000, right);
            Idle();
            bar._panel.SetRoom(left, right); // 让任务栏通知一次
            Idle();
            check(bar, w, Idle);
        }
        finally { bar._settings = null; w.Close(); }
    });

    /// <summary>只把内容放进屏幕外的窗口测试，不真的占用任务栏。</summary>
    void WithBar(Action<BarWindow, Config> check) => ui.Run(() =>
    {
        var saved = new Config { Items = [new() { Id = "@a", Label = "A" }] };
        var (bar, content) = Detached(saved);
        bar._panel.SetRoom(200, 200);
        var host = new System.Windows.Window { Content = content, Left = -20000, ShowActivated = false, ShowInTaskbar = false, Width = 600, Height = 80 };
        try
        {
            host.Show();
            bar.Apply(saved);
            check(bar, saved);
        }
        finally { host.Close(); }
    });

    void WithSettings(Action<SettingsWindow, System.Windows.Controls.TextBox> check) =>
        WithSettings(new Config { Items = [new() { Id = "@gpu_temp", Label = "旧名" }] }, null, w => check(w, FindAll<System.Windows.Controls.TextBox>(w.Shown).First()));

    void WithSettings(Config config, Func<Item, string, bool, bool>? fits, Action<SettingsWindow> check) => ui.Run(() =>
    {
        var w = new SettingsWindow(config)
        {
            Fits = fits ?? ((_, _, _) => true),
            FitsAt = (item, text, right, _) => fits?.Invoke(item, text, right) ?? true,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        try
        {
            w.Show();
            w.Tabs.SelectedIndex = 1; // “位置”页，默认是“内容”页
            w.UpdateLayout();
            check(w);
        }
        finally { w.Close(); }
    });

    static IEnumerable<T> FindAll<T>(System.Windows.DependencyObject root) =>
        Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(root))
            .Select(i => System.Windows.Media.VisualTreeHelper.GetChild(root, i))
            .SelectMany(c => c is T t ? FindAll<T>(c).Prepend(t) : FindAll<T>(c));
}
