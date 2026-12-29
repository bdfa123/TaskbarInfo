using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TaskbarInfo;

/// <param name="Features">HA 的 supported_features，各类实体含义不同。</param>
/// <param name="DeviceClass">例如 cover 是窗帘（curtain）还是车库门（garage）。</param>
public sealed record Entity(string Id, string Name, string State, string Unit, int Features = 0, string DeviceClass = "")
{
    public string Domain => Id.Split('.')[0];

    /// <summary>场景和按钮的状态是上次执行的时间，脚本的“关”是没在运行，都不该照着显示。</summary>
    public string Display => (Domain, State) switch
    {
        ("scene" or "button" or "input_button", not ("" or "unavailable")) or ("script", "off") => "执行",
        ("script", "on") => "运行中",
        _ => Format(State, Unit),
    };

    public static Entity Parse(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object
            || !e.TryGetProperty("entity_id", out var idValue) || idValue.GetString() is not { } id
            || !e.TryGetProperty("attributes", out var attrs) || !e.TryGetProperty("state", out var state))
            throw new JsonException("返回的内容不是 Home Assistant 的实体数据");
        string? Attr(string name) =>
            attrs.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var text = state.GetString() ?? "";
        if (id.StartsWith("weather.") && Weather.TryGetValue(text, out var weather))
            text = attrs.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number
                ? $"{weather} {t.GetDouble():0}°" : weather;
        var features = attrs.TryGetProperty("supported_features", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var n) ? n : 0;
        return new(id, Attr("friendly_name") ?? id, text, Attr("unit_of_measurement") ?? "", features, Attr("device_class") ?? "");
    }

    static readonly Dictionary<string, string> Weather = new()
    {
        ["sunny"] = "晴", ["clear-night"] = "晴", ["partlycloudy"] = "多云", ["cloudy"] = "阴", ["rainy"] = "雨",
        ["pouring"] = "大雨", ["snowy"] = "雪", ["snowy-rainy"] = "雨夹雪", ["hail"] = "冰雹", ["fog"] = "雾",
        ["windy"] = "大风", ["windy-variant"] = "大风", ["lightning"] = "雷暴", ["lightning-rainy"] = "雷雨", ["exceptional"] = "异常天气",
    };

    public static string Format(string state, string unit)
    {
        switch (state)
        {
            case "" or "unavailable" or "unknown": return "—";
            case "on": return "开";
            case "off": return "关";
            case "home": return "在家";
            case "not_home": return "离家";
            case "open": return "开";
            case "opening": return "正在开";
            case "closed": return "关";
            case "closing": return "正在关";
            case "locked": return "已锁";
            case "locking": return "正在锁";
            case "unlocked": return "未锁";
            case "unlocking": return "正在开";
            case "jammed": return "卡住";
            case "playing": return "播放";
            case "paused": return "暂停";
            case "idle": return "空闲";
            case "standby": return "待机";
            case "heat": return "制热";
            case "cool": return "制冷";
            case "heat_cool" or "auto": return "自动";
            case "dry": return "除湿";
            case "fan_only": return "送风";
        }
        if (unit == "") return state;
        if (double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            state = n.ToString(Math.Abs(n) >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture);
        return unit is "%" or "°" or "°C" or "°F" ? state + unit : $"{state} {unit}";
    }
}

/// <summary>Home Assistant 官方 REST API：GET /api/states[/&lt;entity_id&gt;] 读状态，POST /api/services/&lt;种类&gt;/&lt;动作&gt; 控制。</summary>
public static class HomeAssistant
{
    // 不自动跳转：.NET 跳转时会丢掉令牌，用户只会看到误导性的 401。
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>连不上、令牌不对、地址写错等预期内的失败；其余视为程序错误，不吞掉。</summary>
    public static bool IsExpected(Exception e) =>
        e is HttpRequestException or OperationCanceledException or JsonException
            or FormatException; // 地址写错（UriFormatException）或令牌里有非法字符

    public static async Task<List<Entity>> GetAllAsync(string url, string token)
    {
        using var doc = await RequestAsync(url, token, "api/states");
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("返回的内容不是 Home Assistant 的实体列表");
        return [.. doc.RootElement.EnumerateArray().Select(Entity.Parse)];
    }

    public static async Task<Entity> GetAsync(string url, string token, string id)
    {
        using var doc = await RequestAsync(url, token, "api/states/" + Uri.EscapeDataString(id));
        return Entity.Parse(doc.RootElement);
    }

    /// <summary>这一类实体能不能点。报警、数值、更新之类要密码、要参数或者后果大的，只显示。</summary>
    public static bool CanPress(string id) => id.Split('.')[0] is "switch" or "light" or "input_boolean" or "fan" or "humidifier"
        or "remote" or "automation" or "group" or "climate" or "media_player" or "siren" or "cover" or "valve" or "lock" or "water_heater"
        or "script" or "scene" or "button" or "input_button";

    /// <summary>
    /// 照现在的状态，点一下该做什么；null 表示现在不能点。
    /// 不用通用的 homeassistant.toggle：遇到不支持的种类它只写日志，返回的仍是成功。
    /// </summary>
    internal static string? ActionFor(Entity e) => (e.Domain, e.State) switch
    {
        (_, "unavailable") => null,
        ("script" or "scene", _) => $"{e.Domain}/turn_on",
        ("button" or "input_button", _) => $"{e.Domain}/press",
        (_, "" or "unknown") => null, // 不知道现在是开是关，切换就是碰运气
        ("lock", "locked") => "lock/unlock",
        ("lock", "unlocked") => "lock/lock",
        ("group", "on") => "homeassistant/turn_off", // 组用 toggle 会让里面开着的关、关着的开
        ("group", "off") => "homeassistant/turn_on",
        ("lock" or "group", _) => null,
        ("water_heater", "off") => "water_heater/turn_on",
        ("water_heater", _) => "water_heater/turn_off",
        ("media_player", _) when (e.Features & 384) != 384 => "media_player/media_play_pause", // 不能开关电源的
        _ => $"{e.Domain}/toggle",
    };

    /// <summary>点错了后果大的，要再点一下才做。</summary>
    internal static bool IsRisky(Entity e) => e.Domain switch
    {
        "lock" => e.State == "locked",
        "siren" => e.State == "off",
        "valve" or "water_heater" => true,
        "cover" => e.DeviceClass is not ("curtain" or "blind" or "shade" or "shutter" or "awning"), // 自建的车库门常常不写是什么
        _ => false,
    };

    public static async Task<Pressed> PressAsync(string url, string token, string id, bool confirmed)
    {
        var before = await GetAsync(url, token, id); // 显示的状态可能是 10 秒前的
        var action = ActionFor(before) ?? throw new HttpRequestException("现在不能控制");
        if (IsRisky(before) && !confirmed) return Pressed.Confirm;
        (await RequestAsync(url, token, "api/services/" + action, JsonSerializer.Serialize(new { entity_id = id }))).Dispose();
        if (before.Domain is "script" or "scene" or "button" or "input_button") return Pressed.Sent;
        // 命令发到了，设备过一会儿才报告新状态。最多等 5 秒，没变就照实显示
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { while ((await GetAsync(url, token, id)).State == before.State && clock.ElapsedMilliseconds < 5000) await Task.Delay(500); }
        catch (Exception e) when (IsExpected(e)) { } // 只是没读到，不能说命令失败，否则再点一次又切回去了
        return Pressed.Done;
    }

    static async Task<JsonDocument> RequestAsync(string url, string token, string path, string? body = null)
    {
        // "localhost:8123" 这种漏写 http:// 的地址会被解析成合法的 URI，要自己检查协议
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var root) || root.Scheme is not ("http" or "https"))
            throw new UriFormatException();
        using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(root, path));
        if (body is not null) req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await Http.SendAsync(req);
        if (res.Headers.Location is { } to)
            throw new HttpRequestException($"地址被重定向到 {to}，请直接填写最终地址");
        if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new HttpRequestException("令牌无效（HTTP 401）");
        res.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync());
    }
}
