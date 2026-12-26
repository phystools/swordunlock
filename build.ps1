# Builds dist\SwordUnlockSetup.exe from source.
# End users do NOT need to run this script: download pre-compiled SwordUnlockSetup.exe from GitHub Releases
# (https://github.com/phystools/swordunlock/releases).
# Building from source needs: .NET 8 SDK, Visual Studio 2022 Build Tools with C++, SteamVR,
# Python 3, and native avr-gcc + arm-none-eabi-gcc on PATH (or any WSL Ubuntu/Debian distro).
param([switch]$Test, [switch]$RebuildFirmware)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
function Invoke-Step([string]$Name, [scriptblock]$Body) { Write-Host "== $Name"; & $Body; if ($LASTEXITCODE) { throw "$Name failed ($LASTEXITCODE)" } }

function Resolve-Python {
    foreach ($candidate in @('python', 'py')) {
        $cmd = Get-Command $candidate -ErrorAction SilentlyContinue
        if (-not $cmd) { continue }
        # Skip Microsoft Store alias stub if a real interpreter is available
        if ($cmd.Source -like '*\WindowsApps\python*.exe') { continue }
        return $cmd.Source
    }
    $fallback = Get-Command python -ErrorAction SilentlyContinue
    if ($fallback) { return $fallback.Source }
    return $null
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET 8 SDK ('dotnet') was not found on PATH. Install the .NET 8 SDK to build from source, or download pre-compiled SwordUnlockSetup.exe from https://github.com/phystools/swordunlock/releases."
}

$py = Resolve-Python

# Auto-build open-source firmware payloads on a fresh clone (generated *.bin/*.fw are excluded from git).
$samOutputs = @('firmware\samg55\capscan.bin', 'firmware\samg55\hook.bin', 'firmware\samg55\rftap_hook.bin', 'firmware\samg55\rfpace_hook.bin', 'firmware\samg55\bmvrc_hook.bin')
$nrfOutputs = @('firmware\nrf52832\nrfscan.bin', 'firmware\nrf52832\nrf_hook.bin')
if ($Test) {
    $samOutputs += 'firmware\samg55\watchmanv3_app_20181109_capscan.fw'
    $nrfOutputs += 'firmware\nrf52832\watchmanv3_module_nrfscan_raw.bin'
}
$fwTargets = @(
    @{ Name = 'SAMG55 capscan'; Script = 'firmware\samg55\build_capscan.py'; Outputs = $samOutputs },
    @{ Name = 'nRF52832 nrfscan'; Script = 'firmware\nrf52832\build_nrfscan.py'; Outputs = $nrfOutputs },
    @{ Name = 'ATtiny1617 capsense'; Script = 'firmware\attiny1617\build_attiny_capsense.py'; Outputs = @('firmware\attiny1617\attiny1617_capsense_64p.bin') }
)
$needFw = @($fwTargets | Where-Object { $RebuildFirmware -or ($_.Outputs | Where-Object { -not (Test-Path $_) }).Count -gt 0 })
if ($needFw.Count -gt 0) {
    if (-not $py) {
        $scripts = ($needFw | ForEach-Object { $_.Script }) -join ', '
        throw "Missing compiled firmware payloads and Python 3 was not found on PATH. Install Python 3 + native arm-none-eabi-gcc/avr-gcc on PATH (or any WSL Ubuntu/Debian distro with gcc-avr + gcc-arm-none-eabi; set WSL_DISTRO if needed) + SteamVR, then re-run build.ps1 or run: $scripts. (End users can download pre-compiled SwordUnlockSetup.exe from https://github.com/phystools/swordunlock/releases.)"
    }
    foreach ($t in $needFw) {
        Invoke-Step "Firmware ($($t.Name))" { & $py $t.Script }
        $missing = @($t.Outputs | Where-Object { -not (Test-Path $_) })
        if ($missing.Count -gt 0) { throw "Firmware build '$($t.Script)' did not produce: $($missing -join ', ')" }
    }
}

$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"   # NativeAOT looks for vswhere here
Invoke-Step 'Drivers' { cmd /c drivers\build.cmd }
Invoke-Step 'Tracking service' { dotnet publish service -c Release -o build\service --nologo -v q }
if ($Test) {
    if ($py -and (Test-Path 'tests\test_firmware_builders.py')) {
        Invoke-Step 'Firmware builder tests' { & $py -m unittest discover -s tests -p "test_*.py" -v }
    }
    # The native/C# suites do not depend on each other, so they run together while the installer is packed.
    Invoke-Step 'Build core tests' { dotnet build tests\core -c Release --nologo -v q }
    $suites = @(@('build\drivers\bin\native_test.exe'), @('build\drivers\bin\layer_test.exe'), @('tests\core\bin\Release\net8.0-windows\SwordUnlock.Tests.exe', "`"$PSScriptRoot`"")) | ForEach-Object {
        $a = @{ FilePath = (Resolve-Path $_[0]); PassThru = $true; NoNewWindow = $true }; if ($_.Count -gt 1) { $a.ArgumentList = $_[1] }
        $p = Start-Process @a; $null = $p.Handle; $p
    }
}
Invoke-Step 'Installer' { dotnet publish gui -c Release -o dist --nologo -v q }
if ($Test) { $suites | Wait-Process; foreach ($p in $suites) { if ($p.ExitCode -eq 3) { throw "Quit the SwordUnlock tracking service (tray icon), then run the tests again" }; if ($p.ExitCode) { throw "$($p.StartInfo.FileName) tests failed ($($p.ExitCode))" } }; Write-Host 'All tests passed' }
Get-FileHash dist\SwordUnlockSetup.exe -Algorithm SHA256 | Format-List Hash, Path
