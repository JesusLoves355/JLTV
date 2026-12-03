<#
PROJECT XBOX PC X - system check for XSEmu testing.
Read-only: it queries Windows and nvidia-smi and changes nothing. Writes a report to testenv\reports\system-<date>.txt.

Run in PowerShell from the project-xbox-pc-x folder:
    powershell -ExecutionPolicy Bypass -File testenv\check_system.ps1
#>

$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$s) { $lines.Add($s); Write-Host $s }
function Verdict([string]$name, [bool]$ok, [string]$detail) {
    $tag = if ($ok) { 'PASS' } else { 'WARN' }
    Say ("[{0}] {1}: {2}" -f $tag, $name, $detail)
}

Say "PROJECT XBOX PC X system check  $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
Say ''

# --- Windows
$os = Get-CimInstance Win32_OperatingSystem
$build = [int]$os.BuildNumber
$ubr = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue).UBR
Say "Windows: $($os.Caption) build $build.$ubr, $($os.OSArchitecture)"
Verdict 'Windows 10/11 x64' ($os.OSArchitecture -match '64') $os.OSArchitecture
Verdict 'Windows 11 24H2+ (build 26100+), needed for D3D12 GPU upload heaps' ($build -ge 26100) "build $build"

# --- CPU
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
Say "CPU: $($cpu.Name.Trim()), $($cpu.NumberOfCores) cores / $($cpu.NumberOfLogicalProcessors) threads"
Verdict '8+ physical cores (title gets 7 cores)' ($cpu.NumberOfCores -ge 8) "$($cpu.NumberOfCores) cores"

# --- RAM
$ramGB = [math]::Round($os.TotalVisibleMemorySize / 1MB, 1)
Say "RAM: $ramGB GB visible to Windows"
Verdict 'RAM 16 GB+ (XSEmu Core reference PC)' ($ramGB -ge 15) "$ramGB GB"
Verdict 'RAM 32 GB (needed by some memory models)' ($ramGB -ge 30) "$ramGB GB"

# --- GPUs (registry gives true VRAM; Win32_VideoController caps at 4 GB)
Say ''
$classKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}'
Get-ChildItem $classKey -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match '^\d{4}$' } | ForEach-Object {
    $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
    if ($p.DriverDesc) {
        $vram = $p.'HardwareInformation.qwMemorySize'
        $vramGB = if ($vram) { [math]::Round([double]$vram / 1GB, 1) } else { '?' }
        Say "GPU: $($p.DriverDesc)  VRAM $vramGB GB  driver $($p.DriverVersion)"
    }
}

# --- NVIDIA details: driver, VRAM, Resizable BAR (BAR1 size ~ VRAM size means ReBAR is on)
$smi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
if ($smi) {
    $q = & nvidia-smi --query-gpu=name,driver_version,memory.total,pcie.link.gen.max --format=csv,noheader,nounits 2>$null
    Say "nvidia-smi: $q"
    $full = (& nvidia-smi -q -d MEMORY 2>$null) -join "`n"
    $fb = [regex]::Match($full, 'FB Memory Usage[\s\S]*?Total\s*:\s*(\d+)\s*MiB')
    $bar = [regex]::Match($full, 'BAR1 Memory Usage[\s\S]*?Total\s*:\s*(\d+)\s*MiB')
    if ($fb.Success -and $bar.Success) {
        $fbMiB = [int]$fb.Groups[1].Value; $barMiB = [int]$bar.Groups[1].Value
        Verdict 'VRAM 8 GB+' ($fbMiB -ge 7800) "$fbMiB MiB"
        Verdict 'Resizable BAR on (BAR1 >= VRAM)' ($barMiB -ge $fbMiB) "BAR1 $barMiB MiB vs VRAM $fbMiB MiB"
    }
} else {
    Say 'nvidia-smi not found: install the NVIDIA driver, or check VRAM/ReBAR in the NVIDIA app.'
}

# --- Laptop hybrid graphics reminder
$gpus = Get-CimInstance Win32_VideoController
if (($gpus | Measure-Object).Count -gt 1) {
    Say ''
    Say 'NOTE: more than one GPU (laptop hybrid graphics). Set XSEmu programs to "High performance"'
    Say '      in Settings > System > Display > Graphics so they run on the RTX GPU, and plug in the charger.'
}

# --- Free disk
$drive = (Get-Location).Drive
if ($drive) {
    $freeGB = [math]::Round($drive.Free / 1GB, 0)
    Verdict 'Free disk 200 GB+ on this drive (game + shader caches)' ($freeGB -ge 200) "$freeGB GB free on $($drive.Name):"
}

Say ''
Say 'Not checked here: D3D12 Shader Model 6.6, mesh shaders and GPU upload heaps. Every RTX 20/30/40/50'
Say 'card supports SM 6.6 and mesh shaders with a current driver; upload heaps need ReBAR + Windows 11 24H2.'

$reports = Join-Path $PSScriptRoot 'reports'
New-Item -ItemType Directory -Force -Path $reports | Out-Null
$out = Join-Path $reports ("system-{0}.txt" -f (Get-Date -Format 'yyyy-MM-dd'))
$lines | Set-Content -Encoding UTF8 $out
Write-Host ''
Write-Host "Saved $out"
