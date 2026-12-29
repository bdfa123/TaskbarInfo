using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;

namespace TaskbarInfo;

/// <summary>
/// 管理员权限的部分：通过 LibreHardwareMonitor + PawnIO 读 CPU 和主板的温度、功耗、风扇、电压，经只写的命名管道发给界面。
/// 不联网、不接收任何输入；没有界面连接时不读硬件。
/// </summary>
static class SensorHost
{
    public const string PipeName = "TaskbarInfo.Sensor";

    public static int Run()
    {
        var computer = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true };
        computer.Open();
        try
        {
            while (true)
            {
                try
                {
                    using var pipe = CreatePipe();
                    pipe.WaitForConnection();
                    using var writer = new StreamWriter(pipe) { AutoFlush = true };
                    while (true)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(Read(computer.Hardware)));
                        Thread.Sleep(2000);
                    }
                }
                // 界面退出，或管道名暂时被占用：稍后重新等连接
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(1000); }
            }
        }
        finally { computer.Close(); }
    }

    static NamedPipeServerStream CreatePipe()
    {
        // 界面是普通权限，默认的管道权限会拒绝它；这里只给当前用户读权限。
        var security = new PipeSecurity();
        security.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, PipeAccessRights.Read, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
    }

    internal static List<HostSensor> Read(IEnumerable<IHardware> hardware)
    {
        var result = new List<HostSensor>();
        void Add(IHardware hw)
        {
            try { hw.Update(); }
            catch (Exception) { return; } // 某个硬件读不了就跳过它，其他的照常
            foreach (var s in hw.Sensors)
                if (s.SensorType is SensorType.Temperature or SensorType.Power or SensorType.Fan or SensorType.Voltage)
                    result.Add(new(s.Identifier.ToString(), hw.Name, s.Name, s.SensorType.ToString(),
                        s.Value is { } v && float.IsFinite(v) ? v : null)); // JSON 不能表示 NaN
            foreach (var sub in hw.SubHardware) Add(sub); // 主板的传感器芯片挂在下一级
        }
        foreach (var hw in hardware) Add(hw);
        return result;
    }
}
