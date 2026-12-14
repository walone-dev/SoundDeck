$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent (Split-Path -Parent $scriptDir)

$compiler = Get-Command "x86_64-w64-mingw32-clang++.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $compiler) {
    $pkg = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Filter "*LLVM-MinGW*" -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pkg) {
        $compiler = Get-ChildItem $pkg.FullName -Recurse -Filter "x86_64-w64-mingw32-clang++.exe" -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
    }
}
if (-not $compiler) {
    $compiler = Get-Command "x86_64-w64-mingw32-g++.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
}
if (-not $compiler) {
    $compiler = Get-Command "g++.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
}
if (-not $compiler) {
    throw "No MinGW-w64 C++ compiler found. Install LLVM-MinGW (MartinStorsjo.LLVM-MinGW.UCRT) or MinGW-w64 g++."
}

$outDir = Join-Path $scriptDir "bin\x64"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outDll = Join-Path $outDir "SoundDeckApo.dll"

$src = Join-Path $scriptDir "SoundDeckApo.cpp"
$def = Join-Path $scriptDir "SoundDeckApo.def"

Write-Host "Building SoundDeckApo.dll with $compiler ..."
& $compiler -shared -O2 -std=c++17 -fno-exceptions -fno-rtti -Wall -Wextra `
    -static -static-libgcc -static-libstdc++ `
    $src $def -o $outDll `
    -lole32 -ladvapi32 -luuid

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Built: $outDll ($((Get-Item $outDll).Length) bytes)"

# Copy to SoundDeck.UI and SoundDeck.Tests bin folders if they exist
foreach ($dest in @(
    (Join-Path $rootDir "src\SoundDeck.UI\bin\Debug"),
    (Join-Path $rootDir "src\SoundDeck.UI\bin\Release"),
    (Join-Path $rootDir "tests\SoundDeck.Tests\bin\Debug"),
    (Join-Path $rootDir "tests\SoundDeck.Tests\bin\Release")
)) {
    if (Test-Path $dest) {
        Copy-Item -Force $outDll (Join-Path $dest "SoundDeckApo.dll")
        Write-Host "Copied to $dest"
    }
}
