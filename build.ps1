<#
.SYNOPSIS
  Builds The Compactor into .\dist (TheCompactor.exe + compactor.exe).

.PARAMETER SelfContained
  Bundle the .NET runtime so the exes run on PCs without .NET 10 installed
  (bigger files, ~70 MB each). Without it, the PC needs the .NET 10 Desktop Runtime.
#>
param([switch]$SelfContained)

$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot 'dist'

$common = @('-c', 'Release', '-r', 'win-x64', '-p:PublishSingleFile=true', '-o', $dist, '--nologo')
if ($SelfContained) { $common += @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true') }
else { $common += @('--self-contained', 'false') }

dotnet publish (Join-Path $PSScriptRoot 'src\Compactor.App\Compactor.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Building the app failed.' }
dotnet publish (Join-Path $PSScriptRoot 'src\Compactor.Cli\Compactor.Cli.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Building the command-line tool failed.' }

Get-ChildItem $dist -Filter *.pdb | Remove-Item
Write-Host ""
Write-Host "Done:" -ForegroundColor Green
Get-ChildItem $dist -Filter *.exe | ForEach-Object { Write-Host ("  {0}  ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB)) }
