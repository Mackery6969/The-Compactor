<#
.SYNOPSIS
  End-to-end check of compactor.exe: makes test videos with ffmpeg, compresses them,
  and checks that each result fits its size limit and still plays.

.PARAMETER Compactor
  Path to compactor.exe (default: dist\compactor.exe).

.PARAMETER Keep
  Keep the temporary folder with the test videos and results.
#>
param(
    [string]$Compactor = (Join-Path $PSScriptRoot '..\dist\compactor.exe'),
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$Compactor = (Resolve-Path $Compactor).Path
foreach ($tool in 'ffmpeg', 'ffprobe') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is not on PATH." }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('compactor-smoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$in = (New-Item -ItemType Directory (Join-Path $work 'in')).FullName
$out = Join-Path $work 'out'
$script:failures = 0

function New-Clip([string]$Name, [int]$Seconds, [string]$Size, [int]$Fps, [string]$VideoBitrate, [switch]$NoAudio) {
    $path = Join-Path $in $Name
    $ffArgs = @('-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', "testsrc2=size=${Size}:rate=$Fps")
    if (-not $NoAudio) { $ffArgs += @('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000') }
    $ffArgs += @('-t', $Seconds, '-c:v', 'libx264', '-preset', 'ultrafast', '-b:v', $VideoBitrate, '-pix_fmt', 'yuv420p')
    if (-not $NoAudio) { $ffArgs += @('-c:a', 'aac', '-b:a', '192k') }
    & ffmpeg @ffArgs $path
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg could not make $Name." }
    Get-Item $path
}

function Invoke-Compactor([string[]]$Arguments) {
    Write-Host "> compactor $($Arguments -join ' ')" -ForegroundColor Cyan
    # Error messages on stderr are expected in some checks; don't let Windows PowerShell treat them as failures.
    $ErrorActionPreference = 'Continue'
    & $Compactor @Arguments 2>&1 | ForEach-Object { Write-Host "  $_" }
    $LASTEXITCODE
}

function Test-That([bool]$Condition, [string]$Message) {
    if ($Condition) {
        Write-Host "  ok    $Message" -ForegroundColor Green
    } else {
        Write-Host "  FAIL  $Message" -ForegroundColor Red
        if ($env:GITHUB_ACTIONS) { Write-Host "::error title=Smoke test::$Message" }
        $script:failures++
    }
}

function Get-Duration([string]$Path) {
    [double](& ffprobe -v error -show_entries format=duration -of csv=p=0 $Path)
}

function Test-Output([string]$Path, [double]$LimitMB, [double]$MinMB, [double]$Duration, [bool]$HasAudio) {
    $name = Split-Path $Path -Leaf
    if (-not (Test-Path $Path)) { Test-That $false "$name was created"; return }
    $bytes = (Get-Item $Path).Length
    $mb = '{0:N2} MB' -f ($bytes / 1e6)
    Test-That ($bytes -le $LimitMB * 1e6) "$name is $mb, within the $LimitMB MB limit"
    Test-That ($bytes -ge $MinMB * 1e6) "$name is $mb, not far under (at least $MinMB MB)"
    $got = Get-Duration $Path
    Test-That ([math]::Abs($got - $Duration) -lt 0.5) "$name plays for $([math]::Round($got, 2)) s (source $Duration s)"
    $audio = [bool](& ffprobe -v error -select_streams a -show_entries stream=codec_name -of csv=p=0 $Path)
    Test-That ($audio -eq $HasAudio) "$name $(if ($HasAudio) { 'has' } else { 'has no' }) audio"
}

try {
    Write-Host 'Making test videos...'
    $clip   = New-Clip 'clip.mp4'   -Seconds 20 -Size 1280x720  -Fps 30 -VideoBitrate 6M
    $screen = New-Clip 'screen.mkv' -Seconds 10 -Size 1920x1080 -Fps 60 -VideoBitrate 10M -NoAudio
    $tiny   = New-Clip 'tiny.mp4'   -Seconds 4  -Size 320x240   -Fps 30 -VideoBitrate 150k
    Get-ChildItem $in | ForEach-Object { Write-Host ('  {0,-12} {1,8:N2} MB' -f $_.Name, ($_.Length / 1e6)) }
    Test-That ($clip.Length -gt 3e6 -and $screen.Length -gt 3e6) 'test videos are well over the 1 MB target'

    Write-Host ''
    Write-Host 'Folder, 1 MB, 2 at a time (tiny.mp4 should be skipped):'
    $code = Invoke-Compactor @($in, '-s', '1', '-j', '2', '-o', $out)
    Test-That ($code -eq 0) "exit code is 0 (got $code)"
    Test-Output (Join-Path $out 'clip_1MB.mp4')   -LimitMB 1 -MinMB 0.8 -Duration 20 -HasAudio $true
    Test-Output (Join-Path $out 'screen_1MB.mp4') -LimitMB 1 -MinMB 0.8 -Duration 10 -HasAudio $false
    Test-That (-not (Test-Path (Join-Path $out 'tiny_1MB.mp4'))) 'tiny.mp4 was skipped'

    Write-Host ''
    Write-Host 'H.265, flexible size 0.5 MB up to 3 MB:'
    $flex = Join-Path $out 'flex.mp4'
    $code = Invoke-Compactor @($clip.FullName, '-s', '0.5', '-m', '3', '-q', 'decent', '-c', 'h265', '-o', $flex)
    Test-That ($code -eq 0) "exit code is 0 (got $code)"
    Test-Output $flex -LimitMB 3 -MinMB 0.4 -Duration 20 -HasAudio $true

    Write-Host ''
    Write-Host 'Bad input:'
    $code = Invoke-Compactor @('--size', '0', $clip.FullName)
    Test-That ($code -eq 2) "--size 0 is rejected with exit code 2 (got $code)"
}
finally {
    if ($Keep) { Write-Host "Kept test files in $work" }
    else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($script:failures -gt 0) {
    Write-Host "$($script:failures) check(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host 'All checks passed.' -ForegroundColor Green
exit 0   # the bad-input check leaves $LASTEXITCODE at 2
