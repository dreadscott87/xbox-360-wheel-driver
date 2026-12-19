<#
.SYNOPSIS
    Checks that a Windows PC is ready to run the Xbox 360 Wireless Racing Wheel
    bridge, and explains how to fix whatever is missing.

.DESCRIPTION
    It inspects the wireless receiver's driver binding, the vJoy installation,
    whether HidHide is present, and whether ViGEmBus (for the optional virtual
    Xbox 360 controller) is installed, then prints what to do next.

    It changes nothing without asking. Two offers, each only acted on if you
    answer "y": configure vJoy device 1 for the bridge (vJoyConfig, adds the
    RX/RY axes used for the handbrake and clutch), and install ViGEmBus with
    winget if it is missing.

.PARAMETER Raw
    Also report on raw (WinUSB) mode, which is needed to send force commands
    that XInput cannot reach.

.PARAMETER NoInstallPrompt
    Never offer to install anything; just report.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\wheel-setup.ps1
#>

[CmdletBinding()]
param(
    [switch]$Raw,
    [switch]$NoInstallPrompt
)

$ErrorActionPreference = 'Stop'

function Write-Heading([string]$Text) {
    Write-Host ''
    Write-Host $Text -ForegroundColor Cyan
    Write-Host ('=' * $Text.Length) -ForegroundColor Cyan
}

function Write-Good([string]$Text)  { Write-Host "  [ ok ] $Text" -ForegroundColor Green }
function Write-Warn2([string]$Text) { Write-Host "  [warn] $Text" -ForegroundColor Yellow }
function Write-Bad([string]$Text)   { Write-Host "  [fail] $Text" -ForegroundColor Red }
function Write-Step([string]$Text)  { Write-Host "         $Text" -ForegroundColor Gray }

# ---------------------------------------------------------------------------

Write-Heading 'Windows'

$os = Get-CimInstance Win32_OperatingSystem
Write-Host "  $($os.Caption), build $($os.BuildNumber), $($os.OSArchitecture)"
if ([Environment]::Is64BitOperatingSystem) {
    Write-Good '64-bit Windows: use the x64 build of vJoy and of the bridge.'
} else {
    Write-Bad 'This tool targets 64-bit Windows.'
}

# ---------------------------------------------------------------------------

Write-Heading 'Xbox 360 wireless receiver'

# 0719 is the Microsoft receiver; 0291 is the common third-party clone.
$receiverIds = @('VID_045E&PID_0719', 'VID_045E&PID_0291')
$receivers = @()
foreach ($id in $receiverIds) {
    $receivers += Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like "USB\$id*" }
}

if (-not $receivers) {
    Write-Bad 'No receiver found on the USB bus.'
    Write-Step 'Plug the receiver in. If it is already plugged in, try another port'
    Write-Step '(rear ports on the motherboard are the most reliable) and check that'
    Write-Step 'its green light comes on.'
} else {
    foreach ($receiver in $receivers) {
        $isClone = $receiver.InstanceId -like '*PID_0291*'
        $label = if ($isClone) { 'third-party receiver' } else { 'Microsoft receiver' }
        Write-Host "  Found: $($receiver.FriendlyName)  [$label]"
        Write-Host "         $($receiver.InstanceId)"

        $service = (Get-PnpDeviceProperty -InstanceId $receiver.InstanceId `
                        -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue).Data

        switch -Wildcard ($service) {
            'xusb*' {
                Write-Good "Bound to the in-box Xbox driver ($service). XInput mode will work."
            }
            'WinUSB' {
                Write-Good 'Bound to WinUSB. Raw mode will work; XInput mode will NOT.'
            }
            '' {
                Write-Bad 'No driver is bound to this receiver.'
                if ($isClone) {
                    Write-Step 'Third-party receivers often need the driver picked by hand:'
                    Write-Step '  1. Device Manager, find the unknown device'
                    Write-Step '  2. Update driver > Browse my computer > Let me pick from a list'
                    Write-Step '  3. Choose "Xbox 360 Peripherals"'
                    Write-Step '  4. Choose "Xbox 360 Wireless Receiver for Windows"'
                    Write-Step '  The in-box driver is signed and works; it just does not match'
                    Write-Step '  the clone hardware ID automatically.'
                }
            }
            default {
                Write-Warn2 "Bound to an unexpected driver: $service"
            }
        }

        if ($receiver.Status -ne 'OK') {
            Write-Warn2 "Device status is '$($receiver.Status)'."
        }
    }
}

Write-Host ''
$wheels = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -like '*Xbox 360*' -and $_.Class -eq 'XnaComposite' }
if ($wheels) {
    Write-Good "The receiver reports $($wheels.Count) bound controller(s)."
} else {
    Write-Warn2 'No controller is currently bound to the receiver.'
    Write-Step 'Press the round button on the receiver, then hold the connect button'
    Write-Step 'on the wheel until the lights stop chasing.'
}

Write-Host ''
Write-Warn2 'Force feedback needs the AC adapter.'
Write-Step 'On battery power the wheel still reports steering and pedals, but the'
Write-Step 'force feedback and active-resistance motors are unpowered.'

# ---------------------------------------------------------------------------

Write-Heading 'vJoy'

$vjoyDevice = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -like '*vJoy*' }

$vjoyDll = @(
    "$env:ProgramFiles\vJoy\x64\vJoyInterface.dll",
    "${env:ProgramFiles(x86)}\vJoy\x64\vJoyInterface.dll"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($vjoyDevice) {
    Write-Good "Driver present: $($vjoyDevice[0].FriendlyName)"
    foreach ($d in $vjoyDevice) {
        if ($d.Status -ne 'OK') { Write-Warn2 "$($d.FriendlyName): status $($d.Status)" }
    }
} else {
    Write-Bad 'The vJoy driver is not installed.'
    Write-Step 'Install vJoy 2.2.2.0 (the Brunner Innovation build). It is signed with'
    Write-Step 'an EV certificate and attestation-signed by Microsoft, so it installs on'
    Write-Step 'current Windows 11 with Secure Boot and Core Isolation left on.'
    Write-Step 'Older 2.1.x builds use an expired certificate and will not load.'
}

if ($vjoyDll) {
    $version = (Get-Item $vjoyDll).VersionInfo.FileVersion
    Write-Good "vJoyInterface.dll (x64) found: $vjoyDll  [$version]"
} else {
    Write-Warn2 'vJoyInterface.dll (x64) not found in the usual place.'
    Write-Step 'The bridge looks in Program Files\vJoy\x64 and next to its own exe.'
}

Write-Host ''
Write-Host '  Device 1 must be configured with:' -ForegroundColor Gray
Write-Host '    - axes X, Y, Z (steering, pedals) and RX, RY (buttons as axes:' -ForegroundColor Gray
Write-Host '      B is the handbrake on RX by default, RY is free for a clutch)' -ForegroundColor Gray
Write-Host '    - 16 buttons, one POV hat' -ForegroundColor Gray
Write-Host '    - all force feedback effects enabled, or no force will reach the wheel' -ForegroundColor Gray

# The one command that sets all of that up. -f deletes and recreates device 1,
# so it is only run when asked, from an elevated prompt.
$vjoyConfigArgs = @('1', '-f', '-a', 'x', 'y', 'z', 'rx', 'ry', '-b', '16', '-p', '1', '-e', 'all')
$vjoyConfigLine = 'vJoyConfig ' + ($vjoyConfigArgs -join ' ')
$vjoyConfigExe = @(
    "$env:ProgramFiles\vJoy\x64\vJoyConfig.exe",
    "${env:ProgramFiles(x86)}\vJoy\x64\vJoyConfig.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

Write-Host ''
Write-Step "To configure it in one go (elevated prompt, in the vJoy x64 folder):"
Write-Step "  $vjoyConfigLine"

if ($vjoyDevice -and $vjoyConfigExe -and -not $NoInstallPrompt -and [Environment]::UserInteractive) {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        Write-Step 'Run this script from an elevated PowerShell to have it do that for you.'
    } else {
        Write-Host ''
        Write-Host '  This recreates vJoy device 1 (close games and the bridge first; games keep' -ForegroundColor Gray
        Write-Host '  seeing the same device, but re-check their bindings afterwards).' -ForegroundColor Gray
        $answer = Read-Host "  Configure vJoy device 1 now ($vjoyConfigLine)? [y/N]"
        if ($answer -match '^(y|yes)$') {
            & $vjoyConfigExe @vjoyConfigArgs
            if ($LASTEXITCODE -eq 0) {
                Write-Good 'vJoy device 1 configured. Check with: WheelBridge info'
            } else {
                Write-Bad "vJoyConfig exited with code $LASTEXITCODE. Run the line above by hand, or use vJoyConf."
            }
        } else {
            Write-Step 'Left as it is.'
        }
    }
} elseif ($vjoyDevice -and -not $vjoyConfigExe) {
    Write-Step 'vJoyConfig.exe was not found in Program Files\vJoy\x64; use vJoyConf instead.'
}

# ---------------------------------------------------------------------------

Write-Heading 'HidHide (optional but recommended)'

$hidHide = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -like '*HidHide*' }

if ($hidHide) {
    Write-Good 'HidHide is installed.'
    Write-Step 'Hide the physical wheel from games so they bind to the vJoy device'
    Write-Step 'instead of seeing both, and allow-list the bridge executable.'
} else {
    Write-Warn2 'HidHide is not installed.'
    Write-Step 'Without it, games will see both the real wheel and the vJoy device.'
    Write-Step 'Most let you pick, so this is only a convenience.'
}

# ---------------------------------------------------------------------------

if ($Raw) {
    Write-Heading 'Raw (WinUSB) mode'

    Write-Host '  Raw mode lets the bridge send output packets of any shape to the'
    Write-Host '  receiver, which is the only way to reach a force command that XInput'
    Write-Host '  does not expose. The trade-off is that the receiver stops being an'
    Write-Host '  XInput device while WinUSB owns it.'
    Write-Host ''
    Write-Host '  Quickest, from an elevated PowerShell (in-box WinUSB, no Zadig):' -ForegroundColor Gray
    Write-Host '    tools\bind-clone-receiver.ps1 -Driver WinUSB      (switch over)' -ForegroundColor Gray
    Write-Host '    tools\bind-clone-receiver.ps1                     (switch back)' -ForegroundColor Gray
    Write-Host ''
    Write-Host '  Or by hand, to switch over:' -ForegroundColor Gray
    Write-Host '    1. Download Zadig (zadig.akeo.ie).' -ForegroundColor Gray
    Write-Host '    2. Options > List All Devices.' -ForegroundColor Gray
    Write-Host '    3. Select the Xbox 360 Wireless Receiver.' -ForegroundColor Gray
    Write-Host '    4. Pick WinUSB as the target driver and press Replace Driver.' -ForegroundColor Gray
    Write-Host ''
    Write-Host '  To switch back: Device Manager > the receiver > Update driver >' -ForegroundColor Gray
    Write-Host '  Browse > Let me pick > Xbox 360 Peripherals > Xbox 360 Wireless' -ForegroundColor Gray
    Write-Host '  Receiver for Windows. Or just uninstall the device with "delete the' -ForegroundColor Gray
    Write-Host '  driver software" ticked and re-plug it.' -ForegroundColor Gray
}

# ---------------------------------------------------------------------------

Write-Heading 'Virtual Xbox 360 controller (optional)'

Write-Host '  Games such as Assetto Corsa EVO only let an XInput pad drive their menus.'
Write-Host '  With ViGEmBus installed, WheelBridge adds a virtual Xbox 360 controller'
Write-Host '  carrying the wheel''s buttons (Pad.Mode, MenuOnly by default).'
Write-Host ''

$vigem = Get-Service -Name 'ViGEmBus' -ErrorAction SilentlyContinue
if ($vigem) {
    Write-Good "ViGEmBus is installed (service state: $($vigem.Status))."
}
else {
    Write-Warn2 'ViGEmBus is not installed. The bridge works without it; only the virtual controller is missing.'
    Write-Step 'Download: https://github.com/nefarius/ViGEmBus/releases  (BSD-3-Clause; retired by its'
    Write-Step 'author in 2023, still works and is widely used)'
    Write-Step 'Or:       winget install --id ViGEm.ViGEmBus -e'

    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if (-not $NoInstallPrompt -and $winget -and [Environment]::UserInteractive) {
        Write-Host ''
        $answer = Read-Host '  Install ViGEmBus now with winget? It is a kernel driver; Windows will ask for admin rights. [y/N]'
        if ($answer -match '^(y|yes)$') {
            & winget install --id ViGEm.ViGEmBus -e --accept-package-agreements
            if ($LASTEXITCODE -eq 0) {
                Write-Good 'ViGEmBus installed. A reboot is not normally needed; restart WheelBridge.'
            }
            else {
                Write-Bad "winget exited with code $LASTEXITCODE. Install it by hand from the link above."
            }
        }
        else {
            Write-Step 'Left alone.'
        }
    }
}

# ---------------------------------------------------------------------------

Write-Heading 'Next'

Write-Host '  Run the bridge''s own check, which goes further than this script:'
Write-Host '    WheelBridge info' -ForegroundColor White
Write-Host ''
Write-Host '  Then, with the AC adapter plugged in and your hands off the wheel:'
Write-Host '    WheelBridge discover' -ForegroundColor White
Write-Host ''
