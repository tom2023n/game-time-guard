# 注册计划任务：任何普通用户登录时启动 GameGuard，并且每分钟检查一次（被结束后会自动重新启动）
$ErrorActionPreference = 'Stop'
$exe = Join-Path $env:ProgramFiles 'GameGuard\GameGuard.exe'
$action = New-ScheduledTaskAction -Execute $exe -Argument '/monitor'
$t1 = New-ScheduledTaskTrigger -AtLogOn
$t2 = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
try {
    $principal = New-ScheduledTaskPrincipal -GroupId 'S-1-5-32-545' -RunLevel Limited
    Register-ScheduledTask -TaskName 'GameGuard' -Action $action -Trigger $t1,$t2 -Principal $principal -Settings $settings -Force | Out-Null
} catch {
    $principal = New-ScheduledTaskPrincipal -GroupId 'BUILTIN\Users' -RunLevel Limited
    Register-ScheduledTask -TaskName 'GameGuard' -Action $action -Trigger $t1,$t2 -Principal $principal -Settings $settings -Force | Out-Null
}
Write-Host '计划任务已创建：GameGuard'

# 第二个任务：以 SYSTEM 身份运行“执行者”，负责关闭以管理员权限运行的游戏（例如带反作弊的三角洲行动）
$action2 = New-ScheduledTaskAction -Execute $exe -Argument '/enforce'
$b1 = New-ScheduledTaskTrigger -AtStartup
$b2 = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
$principal2 = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName 'GameGuardEnforcer' -Action $action2 -Trigger $b1,$b2 -Principal $principal2 -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName 'GameGuardEnforcer'
Write-Host '计划任务已创建：GameGuardEnforcer'
