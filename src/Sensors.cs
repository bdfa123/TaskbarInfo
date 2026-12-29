using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace TaskbarInfo;

public sealed record HostSensor(string Id, string Hardware, string Name, string Type, float? Value);

/// <summary>界面侧：从管理员进程的管道接收 CPU 和主板传感器。连不上时为空，并每 3 秒重试。</summary>
static class HostSensors
{
    static volatile Dictionary<string, HostSensor> _latest = [];
    public static IReadOnlyDictionary<string, HostSensor> Latest => _latest;

    public static float? CpuPackage(string type) =>
        _latest.Values.FirstOrDefault(s => s.Type == type && s.Name == "CPU Package")?.Value;

    public static void Start() => Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                await ReceiveAsync(SensorHost.PipeName, TimeSpan.FromSeconds(10));
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException or OperationCanceledException) { }
            _latest = [];
            await Task.Delay(3000);
        }
    });

    /// <summary>对方每 2 秒发一次；超过 silence 没动静就当断开，免得一直显示旧温度。</summary>
    internal static async Task ReceiveAsync(string pipeName, TimeSpan silence)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(1000);
        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync(new CancellationTokenSource(silence).Token) is { } line)
            _latest = JsonSerializer.Deserialize<HostSensor[]>(line)!.DistinctBy(s => s.Id).ToDictionary(s => s.Id);
    }
}
