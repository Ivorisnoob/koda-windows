# Build the same Rust client used by Android and iKoda, as a Windows DLL.
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64', 'x86')] [string] $Architecture = 'x64',
    [Parameter(Mandatory)] [string] $Destination
)
$ErrorActionPreference = 'Stop'
$pin = '092e4f43a7b53f64d245a0f8dae15c3ec331cf53'
$target = switch ($Architecture) {
    'x64' { 'x86_64-pc-windows-msvc' }
    'arm64' { 'aarch64-pc-windows-msvc' }
    'x86' { 'i686-pc-windows-msvc' }
}
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("koda-cloud-client-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $work | Out-Null
    git -C $work init --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Cannot initialise native client checkout.' }
    git -C $work fetch --quiet --depth=1 https://github.com/Ivorisnoob/koda-cloud.git $pin
    if ($LASTEXITCODE -ne 0) { throw 'Cannot fetch pinned Koda Cloud client.' }
    git -C $work checkout --quiet --detach FETCH_HEAD
    if ($LASTEXITCODE -ne 0 -or (git -C $work rev-parse HEAD) -ne $pin) { throw 'Unexpected native client revision.' }

    $manifest = Join-Path $work 'client/Cargo.toml'
    $contents = Get-Content -Raw $manifest
    if ($contents -notmatch 'crate-type = \["staticlib", "rlib"\]') { throw 'Native client manifest layout changed.' }
    $contents.Replace('crate-type = ["staticlib", "rlib"]', 'crate-type = ["cdylib", "rlib"]') | Set-Content $manifest
    rustup target add --toolchain stable $target
    if ($LASTEXITCODE -ne 0) { throw "Cannot install Rust target $target." }
    cargo +stable build --locked --release --target $target --manifest-path $manifest
    if ($LASTEXITCODE -ne 0) { throw 'Koda Cloud client build failed.' }
    New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
    Copy-Item -LiteralPath (Join-Path $work "client/target/$target/release/koda_client.dll") -Destination $destinationPath -Force
}
finally { if (Test-Path $work) { Remove-Item -LiteralPath $work -Recurse -Force } }
