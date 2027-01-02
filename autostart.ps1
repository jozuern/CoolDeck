# Starts the cooling together with the PC, before anyone signs in: makes the Windows task "CoolDeck before sign-in", which runs "CoolDeck early" (class Early in CoolDeck.cs).
#   pwsh -File autostart.ps1            make or renew the task (asks for admin rights)
#   pwsh -File autostart.ps1 -Remove    take it away again
# The task runs as you, with your usual rights and without a saved password (S4U), never as administrator: CoolDeck.exe is in a folder that every program of yours may write to.
# As soon as someone signs in, the usual CoolDeck takes over and the task ends.
param([switch]$Remove, [string]$User = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
$ErrorActionPreference = 'Stop'; $name = 'CoolDeck before sign-in'; $exe = Join-Path $PSScriptRoot 'CoolDeck.exe'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')) {
    # the user is passed on: whoever confirms with another administrator's password must not get the task
    $list = '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-User', $User; if ($Remove) { $list += '-Remove' }
    $p = Start-Process (Get-Process -Id $PID).Path $list -Verb RunAs -WindowStyle Hidden -PassThru -Wait; if ($p.ExitCode) { throw "It did not work (exit code $($p.ExitCode))." }
    $there = $null -ne (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue); if ($there -eq [bool]$Remove) { throw 'The task is not as it should be.' }; Write-Host $(if ($Remove) { 'The task is gone.' } else { 'CoolDeck now starts with the PC.' }); return
}
if ($Remove) { Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false; return }
if (-not (Test-Path $exe)) { throw "$exe is missing. Run build.cmd first." }
$s = New-Object -ComObject Schedule.Service; $s.Connect(); $t = $s.NewTask(0); $t.RegistrationInfo.Description = 'Controls pump and fans from the start of the PC until someone signs in. Made by autostart.ps1.'
$t.Principal.UserId = $User; $t.Principal.LogonType = 2; $t.Principal.RunLevel = 0      # S4U, usual rights
[void]$t.Triggers.Create(8)      # when the PC starts
$a = $t.Actions.Create(0); $a.Path = $exe; $a.Arguments = 'early'; $a.WorkingDirectory = $PSScriptRoot
# no time limit (the usual one is three days), usual priority (tasks run below it, and the cooling matters most under load), again if it fails
$o = $t.Settings; $o.ExecutionTimeLimit = 'PT0S'; $o.Priority = 5; $o.DisallowStartIfOnBatteries = $false; $o.StopIfGoingOnBatteries = $false; $o.MultipleInstances = 2; $o.RestartCount = 3; $o.RestartInterval = 'PT1M'; $o.StartWhenAvailable = $false; $o.AllowHardTerminate = $true
# you may look at it and start it, only administrators may change it
[void]$s.GetFolder('\').RegisterTaskDefinition($name, $t, 6, $null, $null, 2, "D:(A;;FA;;;BA)(A;;FA;;;SY)(A;;GRGX;;;$User)")
