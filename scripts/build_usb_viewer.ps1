[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$NativeDirectory,
    [string]$OutputDirectory,
    [string]$AppleSupportPackagePath,
    [string]$AppleUsbDriverDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root 'outputs/iPhoneView-win-x64'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if ([bool]$AppleSupportPackagePath -ne [bool]$AppleUsbDriverDirectory) {
    throw 'Offline driver builds require the Apple support MSI and the signed Apple USB driver directory.'
}

function Publish-ViewerComponent([string]$Project, [string]$Destination = $OutputDirectory) {
    & $Dotnet publish $Project -c Release -r win-x64 --self-contained true -o $Destination
    if ($LASTEXITCODE) { throw "Publish failed for $Project." }
}

Push-Location -LiteralPath $root
try {
    if (!$NativeDirectory) {
        cmake --preset windows-x64 '-DIPHONEMIRROR_VERSION=1.8.5-pre6'
        if ($LASTEXITCODE) { throw 'CMake configuration failed.' }
        cmake --build --preset windows-x64-release --target iPhoneMirror.Core iPhoneMirror.UsbConfigurationSwitch
        if ($LASTEXITCODE) { throw 'Native viewer build failed.' }
        $NativeDirectory = Join-Path $root 'build/native/src/Core/Release'
    }

    Publish-ViewerComponent 'src/UsbViewer/iPhoneView.csproj'

    if ($AppleSupportPackagePath) {
        . (Join-Path $PSScriptRoot 'AppleSupportPackage.ps1')
        $driverDirectory = Join-Path $OutputDirectory 'drivers'
        $usbDirectory = Join-Path $driverDirectory 'apple-usb'
        $catalog = Get-AuthenticodeSignature -LiteralPath (Join-Path $AppleUsbDriverDirectory 'AppleUSB.cat')
        if ($catalog.Status -ne 'Valid' -or $catalog.SignerCertificate.Subject -notlike 'CN=Microsoft Windows Hardware Compatibility Publisher,*') {
            throw 'The bundled Apple USB driver catalog signature is not trusted.'
        }
        New-Item -ItemType Directory -Path $usbDirectory -Force | Out-Null
        $manifest = Get-Content -Raw -LiteralPath 'config/offline-apple-usb-driver.json' | ConvertFrom-Json
        foreach ($entry in $manifest.PSObject.Properties) {
            $name = $entry.Name
            $source = Get-Item -LiteralPath (Join-Path $AppleUsbDriverDirectory $name)
            if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Invalid Apple USB driver file: $name"
            }
            Copy-Item -LiteralPath $source.FullName -Destination $usbDirectory -Force
            if ((Get-FileHash -LiteralPath (Join-Path $usbDirectory $name)).Hash -ne $entry.Value) {
                throw "Bundled Apple USB driver hash mismatch: $name"
            }
        }
        Copy-TrustedAppleSupportPackage $AppleSupportPackagePath $driverDirectory | Out-Host
        Publish-ViewerComponent 'src/DriverInstaller/iPhoneMirror.DriverInstaller.csproj' $driverDirectory
        if (!(Test-Path -LiteralPath (Join-Path $driverDirectory 'iPhoneMirror.Driver.exe') -PathType Leaf)) {
            throw 'The standalone offline driver installer was not published.'
        }
    }

    Copy-Item -LiteralPath @(
        (Join-Path $NativeDirectory 'iPhoneMirror.Core.dll')
        (Join-Path $NativeDirectory 'iPhoneMirror.UsbConfigurationSwitch.exe')
        'third_party/libusb/bin/x64/libusb-1.0.dll'
        'src/DriverInstaller/Assets/libusb-win32-1.2.6.0/amd64/libusb0.dll'
        'LICENSE'
        'THIRD_PARTY_NOTICES.md'
        'docs/USB_VIEWER.vi.md'
        'NOTICE_YUDIOR.md'
    ) -Destination $OutputDirectory -Force

    $decoderDirectory = Join-Path $OutputDirectory 'Wireless'
    $licenseDirectory = Join-Path $OutputDirectory 'licenses'
    New-Item -ItemType Directory -Path $decoderDirectory, $licenseDirectory -Force | Out-Null
    Copy-Item -LiteralPath @(
        'third_party/airplay-server/bin/x64/avcodec-58.dll'
        'third_party/airplay-server/bin/x64/avutil-56.dll'
        'third_party/airplay-server/LICENSE-FFMPEG-LGPL-2.1.txt'
        'third_party/airplay-server/NOTICE-FFMPEG-BUILD.txt'
        'third_party/airplay-server/SOURCE.md'
    ) -Destination $decoderDirectory -Force
    Copy-Item -LiteralPath 'third_party/libusb/COPYING' -Destination (Join-Path $licenseDirectory 'libusb-1.0.txt') -Force
    Copy-Item -LiteralPath 'third_party/libusb-win32/COPYING_LGPL.txt' -Destination (Join-Path $licenseDirectory 'libusb0.txt') -Force

    foreach ($file in 'iPhoneMirror.Driver.exe', 'iPhoneMirror.Driver.deps.json', 'iPhoneMirror.Driver.runtimeconfig.json') {
        $standaloneDriverFile = Join-Path $OutputDirectory $file
        if (Test-Path -LiteralPath $standaloneDriverFile -PathType Leaf) {
            Remove-Item -LiteralPath $standaloneDriverFile
        }
    }
    Write-Host (Join-Path $OutputDirectory 'Yudior.exe')
}
finally {
    Pop-Location
}
