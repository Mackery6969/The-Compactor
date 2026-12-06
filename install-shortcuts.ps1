<#
.SYNOPSIS
  Adds The Compactor to the right-click "Send to" menu and the Start menu.
  Run .\build.ps1 first. Remove the shortcuts any time by deleting them
  (Win+R -> shell:sendto, and Start menu -> right-click -> Open file location).
#>
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'dist\TheCompactor.exe'
if (-not (Test-Path $exe)) { throw "Build first: .\build.ps1 (looked for $exe)" }

$shell = New-Object -ComObject WScript.Shell
$targets = @(
    (Join-Path ([Environment]::GetFolderPath('SendTo')) 'The Compactor.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'The Compactor.lnk')
)
foreach ($lnk in $targets) {
    $s = $shell.CreateShortcut($lnk)
    $s.TargetPath = $exe
    $s.WorkingDirectory = Split-Path $exe
    $s.IconLocation = "$exe,0"
    $s.Description = 'Compress videos to a target file size'
    $s.Save()
    Write-Host "Created $lnk"
}
Write-Host "Right-click any videos -> Send to -> The Compactor." -ForegroundColor Green
