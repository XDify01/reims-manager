#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$MsysRoot,[switch]$WinQ,[string]$ExistingQemuDirectory)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. "$repo/backend/engine-package.ps1"
$pin=if ($WinQ) {
    Get-Content -Raw -LiteralPath "$repo/backend/winq-engine-lock.json" | ConvertFrom-Json -AsHashtable
} else { Get-ReimsEngineLock }
if ($ExistingQemuDirectory) {
    if (!$WinQ) { throw '-ExistingQemuDirectory requires -WinQ.' }
    $ExistingQemuDirectory=[IO.Path]::GetFullPath($ExistingQemuDirectory)
    foreach ($name in @('qemu-system-x86_64.exe','qemu-img.exe','qemu-io.exe','reims_vgpu_c.dll','libvirglrenderer-1.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $ExistingQemuDirectory $name) -PathType Leaf)) {
            throw "Existing QEMU directory is missing $name."
        }
    }
}
$MsysRoot=[IO.Path]::GetFullPath($MsysRoot)
$requiredMsysTools=@('usr/bin/bash.exe','usr/bin/make.exe','ucrt64/bin/clang.exe',
    'ucrt64/bin/lld-link.exe','ucrt64/bin/llvm-objcopy.exe','ucrt64/bin/python.exe',
    'ucrt64/bin/pkg-config.exe','ucrt64/bin/vulkan-1.dll')
if ($pin.sources.Contains('libusb')) {
    $requiredMsysTools+=@('usr/bin/autoreconf','usr/bin/automake','usr/bin/libtoolize','ucrt64/bin/llvm-windres.exe')
}
foreach ($tool in $requiredMsysTools) {
    if (!(Test-Path -LiteralPath (Join-Path $MsysRoot $tool) -PathType Leaf)) {
        throw "MSYS2 prerequisite missing: $tool under $MsysRoot. Install the engine build dependencies before retrying."
    }
}
$rustup=(Get-Command rustup.exe -ErrorAction Stop).Source
[void](Get-Command git.exe -ErrorAction Stop)
# Only the build runner needs 7-Zip. The downloaded installer is extracted, not installed.
$host7zip=Join-Path $env:ProgramFiles '7-Zip/7z.exe'
if (!(Test-Path -LiteralPath $host7zip)) { $host7zip=(Get-Command 7z.exe -ErrorAction Stop).Source }
$artifacts=Join-Path $repo 'artifacts/engine'
$archive=Join-Path $artifacts $pin.asset
if (Test-Path -LiteralPath $archive) { throw "Move the existing engine archive before building: $archive" }
$work=Join-Path $repo '.work/engine-build'
if (Test-Path -LiteralPath $work) { throw 'Use a fresh engine build directory.' }
New-Item -ItemType Directory -Path $work | Out-Null
$downloads=Join-Path $work 'downloads'; New-Item -ItemType Directory -Path $downloads | Out-Null
function Invoke-EngineGit([string[]]$Arguments) {
    & git.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Pinned source checkout failed.' }
}
function Checkout($Source, [string]$Destination) {
    Invoke-EngineGit -Arguments @('init',$Destination)
    Invoke-EngineGit -Arguments @('-C',$Destination,'config','core.autocrlf','false')
    Invoke-EngineGit -Arguments @('-C',$Destination,'remote','add','origin',$Source.repository)
    Invoke-EngineGit -Arguments @('-C',$Destination,'fetch','--depth=1','origin',$Source.commit)
    Invoke-EngineGit -Arguments @('-C',$Destination,'checkout','--detach','FETCH_HEAD')
    $actual=(& git -C $Destination rev-parse HEAD) -join ''
    if ($LASTEXITCODE -ne 0 -or $actual -ne $Source.commit) { throw 'Source revision mismatch.' }
}
$source=Join-Path $work 'reims'
Checkout $pin.sources.reims $source
Checkout $pin.sources.qemu (Join-Path $source 'vendor/qemu')
$cargo=Get-Content -Raw (Join-Path $source 'Cargo.toml')
if (!$cargo.Contains($pin.sources.metal2vulkan.commit)) { throw 'Reims no longer pins the expected graphics runtime.' }
foreach ($item in @($pin.opencore, $pin.seven_zip)) { Get-ReimsPinnedDownload $item.url $item.sha256 (Join-Path $downloads $item.file) }
foreach ($name in $pin.firmware.files.Keys) {
    Get-ReimsPinnedDownload "https://raw.githubusercontent.com/qemu/qemu/$($pin.firmware.commit)/pc-bios/$name" $pin.firmware.files[$name] (Join-Path $downloads $name)
}
$seven=Join-Path $work '7zip'
& $host7zip e '-y' "-o$seven" (Join-Path $downloads $pin.seven_zip.file) '7z.exe' '7z.dll' 'License.txt' 'readme.txt'
if ($LASTEXITCODE -ne 0) { throw '7-Zip extraction failed.' }
$env:REIMS_PROJECT_ROOT_OVERRIDE=$source
$env:REIMS_MSYS2_ROOT=[IO.Path]::GetFullPath($MsysRoot)
. "$source/scripts/windows/environment.ps1"
$libusbSource=$null; $libusbPrefix=$null; $driverPackage=$null
if ($pin.sources.Contains('libusb')) {
    $libusbSource=Join-Path $work 'libusb-source'
    Checkout $pin.sources.libusb $libusbSource
    $libusbWork=Join-Path $work 'libusb-build'
    $libusbPrefix=Join-Path $libusbWork 'install'
    New-Item -ItemType Directory -Path "$libusbWork/source","$libusbWork/build" -Force | Out-Null
    $snapshot=Join-Path $libusbWork 'source.tar'
    Invoke-EngineGit -Arguments @('-C',$libusbSource,'archive','--format=tar',"--output=$snapshot",$pin.sources.libusb.commit)
    $env:REIMS_LIBUSB_WORK=$libusbWork
    $env:REIMS_LIBUSB_PREFIX=$libusbPrefix
    Invoke-ReimsMsys 'set -e; work="$(cygpath -u "$REIMS_LIBUSB_WORK")"; tar -xf "$work/source.tar" -C "$work/source"; cd "$work/source"; ./bootstrap.sh; cd "$work/build"; export MSYS2_ARG_CONV_EXCL="-ffile-prefix-map="; RC=llvm-windres.exe CC=clang CFLAGS="-O2 -g0 -ffile-prefix-map=\"$(cygpath -m "$work/source")=/src/libusb\" -ffile-prefix-map=../../source=/src/libusb" ../source/configure --host=x86_64-w64-mingw32 --prefix="$(cygpath -m "$REIMS_LIBUSB_PREFIX")" --enable-shared --disable-static --disable-tests-build --disable-examples-build; make -j1; make -j1 install; strip --strip-unneeded "$(cygpath -u "$REIMS_LIBUSB_PREFIX")/bin/libusb-1.0.dll"'
    $dll=Join-Path $libusbPrefix 'bin/libusb-1.0.dll'
    @{schema=1;source=$pin.sources.libusb;sha256=(Get-FileHash -LiteralPath $dll).Hash.ToLowerInvariant()} |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $libusbPrefix 'reims-libusb-build.json') -Encoding utf8NoBOM
    # Native pkgconf uses semicolon-separated Windows paths. The login
    # shell replaces PKG_CONFIG_PATH, so set it after the profile runs.
    $env:REIMS_PINNED_PKG_CONFIG_PATH=(Join-Path $libusbPrefix 'lib/pkgconfig').Replace('\','/')
    $env:PKG_CONFIG_LIBDIR=($env:REIMS_PINNED_PKG_CONFIG_PATH,(Join-Path $MsysRoot 'ucrt64/lib/pkgconfig'),(Join-Path $MsysRoot 'ucrt64/share/pkgconfig')) -join ';'
    $env:PKG_CONFIG_LIBDIR=$env:PKG_CONFIG_LIBDIR.Replace('\','/')
    $env:PKG_CONFIG_PATH=$env:REIMS_PINNED_PKG_CONFIG_PATH
    $env:MSYS2_ENV_CONV_EXCL=(@($env:MSYS2_ENV_CONV_EXCL,'PKG_CONFIG_LIBDIR') | Where-Object { $_ }) -join ';'
    Invoke-ReimsMsys 'set -e; export MSYS2_ENV_CONV_EXCL="${MSYS2_ENV_CONV_EXCL};PKG_CONFIG_PATH"; export PKG_CONFIG_PATH="$REIMS_PINNED_PKG_CONFIG_PATH"; expected="$(cygpath -au "$REIMS_LIBUSB_PREFIX")/lib/pkgconfig/libusb-1.0.pc"; actual="$(pkg-config --path libusb-1.0)"; if ! [[ -n "$actual" && "$(cygpath -au "$actual")" -ef "$expected" ]]; then echo "Expected libusb pkg-config file: $expected; selected: $actual" >&2; exit 1; fi'
    & "$PSScriptRoot/fetch-iphone-usb-driver.ps1" -ArchiveDirectory $downloads
    $driverPackage=Join-Path $work 'iphone-usb-driver'
    & "$PSScriptRoot/bundle-iphone-usb-driver.ps1" -ArchiveDirectory $downloads -OutputDirectory $driverPackage -SevenZip (Join-Path $seven '7z.exe') | Out-Null
}
# The toolchain lives in the build workspace, but rustup itself is installed outside it.
& $rustup toolchain install $env:RUSTUP_TOOLCHAIN --profile minimal --no-self-update
if ($LASTEXITCODE -ne 0) { throw 'Rust toolchain installation failed.' }
Invoke-ReimsMsys 'pacman -Q > "$TEMP/../diagnostics/msys2-packages-current.txt"'
# The pinned xtask dist copies the committed C header; only header/check needs external cbindgen.
if ($WinQ) {
    $virglSource=Join-Path $work 'virglrenderer'
    $virglPrefix=Join-Path $work 'virgl-install'
    Checkout $pin.sources.virglrenderer $virglSource
    $env:WINQ_REIMS_SOURCE=$source
    $env:WINQ_VIRGL_SOURCE=$virglSource
    $env:WINQ_VIRGL_PREFIX=$virglPrefix
    if (!$ExistingQemuDirectory) {
        Invoke-ReimsMsys 'set -e; cd "$(cygpath -u "$WINQ_VIRGL_SOURCE")"; build="$(cygpath -u "$WINQ_VIRGL_PREFIX")-build"; CC=clang CXX=clang++ meson setup "$build" --prefix="$(cygpath -m "$WINQ_VIRGL_PREFIX")" --libdir=lib --buildtype=release -Dvenus=true -Dvideo=true -Dtests=false; meson compile -C "$build"; meson install -C "$build" --no-rebuild'
    }

    Push-Location $source
    try {
        Invoke-ReimsMsys 'MSYS2_ARG_CONV_EXCL="*" make -C firmware OS=Windows_NT BUILD="$(cygpath -m "$CARGO_TARGET_DIR")/firmware" rom'
        cargo xtask dist --platform vulkan --profile release
        if ($LASTEXITCODE -ne 0) { throw 'Native Reims distribution build failed.' }
        if (!$ExistingQemuDirectory) {
            New-Item -ItemType Directory -Path "$source/build/qemu" -Force | Out-Null
            Invoke-ReimsMsys 'set -e; cd "$(cygpath -u "$WINQ_REIMS_SOURCE")/build/qemu"; export MSYS2_ENV_CONV_EXCL="${MSYS2_ENV_CONV_EXCL:-};PKG_CONFIG_PATH"; export PKG_CONFIG_PATH="$(cygpath -m "$CARGO_TARGET_DIR")/dist-vulkan/lib/pkgconfig;$(cygpath -m "$WINQ_VIRGL_PREFIX")/lib/pkgconfig;${REIMS_PINNED_PKG_CONFIG_PATH:-}"; WINDRES=llvm-windres CC_LD=lld CXX_LD=lld ../../vendor/qemu/configure --target-list=x86_64-softmmu --cc=clang --cxx=clang++ --extra-ldflags=-fuse-ld=lld --enable-whpx --disable-kvm --disable-hvf --enable-pvg --enable-opengl --enable-virglrenderer --enable-libusb --enable-sdl --enable-slirp --disable-gtk --disable-vnc --disable-spice --disable-gnutls --disable-curses --disable-nettle --disable-rust --disable-werror --disable-docs && ninja -j4 qemu-system-x86_64.exe qemu-img.exe qemu-io.exe'
        }
    } finally { Pop-Location }
} else {
    & "$source/scripts/windows/build.ps1" -Profile release
    if ($LASTEXITCODE -ne 0) { throw 'Native engine build failed.' }
}
$trees=@(@($source,$pin.sources.reims.commit),@((Join-Path $source 'vendor/qemu'),$pin.sources.qemu.commit))
if ($libusbSource) { $trees+=,@($libusbSource,$pin.sources.libusb.commit) }
foreach ($tree in $trees) {
    $head=(& git -C $tree[0] rev-parse HEAD) -join ''
    if ($LASTEXITCODE -ne 0 -or $head -ne $tree[1]) { throw 'Source revision changed during the build.' }
    $status=@('-C',$tree[0],'status','--porcelain','--untracked-files=normal')
    if ($tree[0] -eq $source) { $status+=@('--','.',':(exclude)vendor/qemu') }
    $changes=(& git @status) -join ''
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Build source changed; refusing to publish mismatched binaries.' }
}
$package=Join-Path $work 'package'
$python=Join-Path $MsysRoot 'ucrt64/bin/python.exe'
$extra=@()
if ($WinQ) {
    $extra+=@('--winq','--virgl-source',$virglSource,'--reims-dist',(Join-Path $env:CARGO_TARGET_DIR 'dist-vulkan'))
    if ($ExistingQemuDirectory) { $extra+=@('--existing-winq',$ExistingQemuDirectory) }
    else { $extra+=@('--virgl-prefix',$virglPrefix) }
}
if ($libusbSource) { $extra+=@('--libusb-source',$libusbSource,'--libusb-build',$libusbPrefix,'--iphone-driver-package',$driverPackage) }
& $python -X utf8 "$PSScriptRoot/package_engine.py" --source $source --msys $MsysRoot --downloads $downloads --sevenzip $seven --output $package @extra
if ($LASTEXITCODE -ne 0) { throw 'Engine packaging failed.' }
[void](Read-ReimsEngine $package -VerifyFiles)
Test-ReimsNativeEngine $package
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
[IO.Compression.ZipFile]::CreateFromDirectory($package,$archive,[IO.Compression.CompressionLevel]::Optimal,$false)
(Get-FileHash -LiteralPath $archive).Hash.ToLower()+'  '+$pin.asset | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
Copy-Item -LiteralPath "$package/reims-engine.json" -Destination $artifacts
Write-Output "Engine package ready: $archive"
