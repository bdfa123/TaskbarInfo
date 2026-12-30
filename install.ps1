# 安装 / 更新：.\install.ps1      卸载：.\install.ps1 -Uninstall
# 会弹一次 UAC：程序要放进 Program Files，并注册两个登录时启动的计划任务（界面用普通权限，读 CPU 的用管理员权限）。
param([switch]$Uninstall, [string]$ElevatedForUser)
$ErrorActionPreference = 'Stop'
$dest = "$env:ProgramFiles\TaskbarInfo"
$exe = "$dest\TaskbarInfo.exe"
$ui = 'TaskbarInfo'
$sensor = 'TaskbarInfo Sensor'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$publish = "$PSScriptRoot\publish"

function Stop-App($pathPattern) { Get-Process TaskbarInfo -ErrorAction SilentlyContinue | Where-Object Path -like $pathPattern | Stop-Process -Force }

if ($ElevatedForUser) {
    # ---- 管理员部分 ----
    try {
        # 先完整复制到旁边，成功后再动旧版本
        if (Test-Path "$dest.new") { Remove-Item "$dest.new" -Recurse -Force }
        if (-not $Uninstall) { Copy-Item $publish "$dest.new" -Recurse }
        foreach ($task in $ui, $sensor) {
            if (Get-ScheduledTask $task -ErrorAction SilentlyContinue) {
                Stop-ScheduledTask $task
                Unregister-ScheduledTask $task -Confirm:$false
            }
        }
        Stop-App $exe
        # 刚停掉时文件可能还被占着一会儿。删到一半就失败的话，新旧两版都没了
        for ($i = 0; Test-Path $dest; $i++) {
            try { Remove-Item $dest -Recurse -Force }
            catch { if ($i -ge 20) { throw }; Start-Sleep -Milliseconds 500 }
        }
        if (-not $Uninstall) {
            Rename-Item "$dest.new" $dest
            # 计划任务的优先级默认低于正常，登录时或游戏占满 CPU 时会被挤住（温度会变成“—”），所以两个都改成正常
            Register-ScheduledTask $sensor `
                -Action (New-ScheduledTaskAction -Execute $exe -Argument '--sensor') `
                -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $ElevatedForUser) `
                -Principal (New-ScheduledTaskPrincipal -UserId $ElevatedForUser -LogonType Interactive -RunLevel Highest) `
                -Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                    -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 5 -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)) `
                -Description '读取 CPU 和主板的温度、功耗、风扇、电压，供任务栏组件 TaskbarInfo 显示' | Out-Null
            # 界面不用注册表的 Run 自启：Windows 会让那些程序排队一个个启动，常常要等几分钟
            Register-ScheduledTask $ui `
                -Action (New-ScheduledTaskAction -Execute $exe) `
                -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $ElevatedForUser) `
                -Principal (New-ScheduledTaskPrincipal -UserId $ElevatedForUser -LogonType Interactive -RunLevel Limited) `
                -Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                    -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 5) `
                -Description '在任务栏上显示 TaskbarInfo' | Out-Null
            Start-ScheduledTask $sensor
            Start-ScheduledTask $ui
        }
        exit 0
    }
    catch { Write-Host $_ -ForegroundColor Red; Start-Sleep 15; exit 1 }
}

# ---- 普通权限部分 ----
if (-not $Uninstall) {
    # 从源码目录直接运行的副本会占住编译输出和单实例锁
    Stop-App "$PSScriptRoot\*"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    & "$env:ProgramFiles\dotnet\dotnet.exe" publish "$PSScriptRoot\src" -c Release -o $publish -nologo -v q
    if ($LASTEXITCODE) { throw '编译失败' }
}
$arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
    '-ElevatedForUser', "`"$([Security.Principal.WindowsIdentity]::GetCurrent().Name)`"")
if ($Uninstall) { $arguments += '-Uninstall' }
$p = Start-Process (Get-Process -Id $PID).Path -Verb RunAs -Wait -PassThru -ArgumentList $arguments
if ($p.ExitCode) { throw '管理员步骤失败' }

Remove-ItemProperty $run -Name TaskbarInfo -ErrorAction SilentlyContinue # 旧版本的自启动方式
if ($Uninstall) {
    "已卸载。设置保留在 $env:APPDATA\TaskbarInfo，不需要可以手动删除。"
}
else {
    '已安装并启动，以后登录 Windows 时自动运行。'
}
