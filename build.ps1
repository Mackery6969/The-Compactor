<#
.SYNOPSIS
  Builds The Compactor into .\dist (TheCompactor.exe + compactor.exe).

.PARAMETER SelfContained
  Bundle the .NET runtime so the exes run on PCs without .NET 10 installed
  (bigger files, ~70 MB each). Without it, the PC needs the .NET 10 Desktop Runtime.

.PARAMETER Version
  Version stamped into the exes, e.g. 1.2.0 (default 1.0.0).

.PARAMETER Output
  Folder to put the exes in (default .\dist).
#>
param(
    [switch]$SelfContained,
    [string]$Version,
    [string]$Output = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'

$common = @('-c', 'Release', '-r', 'win-x64', '-p:PublishSingleFile=true', '-o', $Output, '--nologo')
if ($SelfContained) { $common += @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true') }
else { $common += @('--self-contained', 'false') }
if ($Version) { $common += "-p:Version=$Version" }

dotnet publish (Join-Path $PSScriptRoot 'src\Compactor.App\Compactor.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Building the app failed.' }
dotnet publish (Join-Path $PSScriptRoot 'src\Compactor.Cli\Compactor.Cli.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Building the command-line tool failed.' }

Get-ChildItem $Output -Filter *.pdb | Remove-Item
Write-Host ""
Write-Host "Done:" -ForegroundColor Green
Get-ChildItem $Output -Filter *.exe | ForEach-Object { Write-Host ("  {0}  ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB)) }
