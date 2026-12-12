$ErrorActionPreference = 'Stop'

function Confirm-Command([string]$Activity) {
    if ($LASTEXITCODE -ne 0) { throw "$Activity failed with exit code $LASTEXITCODE." }
}

$dependencies = Join-Path $PSScriptRoot '.deps'
New-Item -ItemType Directory -Force -Path $dependencies | Out-Null
$engine = Join-Path $dependencies 'neoxtractor'
$revision = 'c48b1d0866e4898658033c4c62c3efc95ab189d6'
if (-not (Test-Path -LiteralPath "$engine/.git")) {
    git init --quiet $engine
    Confirm-Command 'NeoXtractor repository setup'
}
if ((git -C $engine rev-parse --verify --quiet HEAD) -ne $revision) {
    git -C $engine fetch --quiet --depth 1 'https://github.com/NeoXtractor/NeoXtractor.git' $revision
    Confirm-Command 'NeoXtractor download'
    git -C $engine checkout --quiet --detach FETCH_HEAD
    Confirm-Command 'NeoXtractor checkout'
}

$pythonEnv = Join-Path $dependencies 'python'
$python = Join-Path $pythonEnv 'Scripts/python.exe'
if (-not (Test-Path -LiteralPath $python)) {
    $uv = Get-Command uv -CommandType Application -ErrorAction SilentlyContinue
    if ($uv) {
        $uvPath = $uv.Source
    } else {
        $bootstrap = Join-Path $dependencies 'bootstrap'
        $uvPath = Join-Path $bootstrap 'Scripts/uv.exe'
        if (-not (Test-Path -LiteralPath $uvPath)) {
            py -3 -m venv $bootstrap
            Confirm-Command 'Codec bootstrap environment creation'
            & (Join-Path $bootstrap 'Scripts/python.exe') -m pip install uv==0.13.13
            Confirm-Command 'uv installation'
        }
    }
    $previousInstallDir = $env:UV_PYTHON_INSTALL_DIR
    try {
        $env:UV_PYTHON_INSTALL_DIR = Join-Path $dependencies 'runtime'
        & $uvPath python install 3.12 --no-bin
        Confirm-Command 'Python 3.12 installation'
        $runtimePython = & $uvPath python find --managed-python 3.12
        Confirm-Command 'Python 3.12 lookup'
        & $uvPath venv --seed --python $runtimePython $pythonEnv
        Confirm-Command 'Codec Python environment creation'
    } finally {
        $env:UV_PYTHON_INSTALL_DIR = $previousInstallDir
    }
}

& $python -m pip install -r (Join-Path $PSScriptRoot 'requirements.txt') PyInstaller==6.22.3
Confirm-Command 'Codec dependency installation'

switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()) {
    'X64' {
        $asset = 'pycdc-x86_64-windows.exe'
        $sha256 = '8b01317cf4a8d098d65dacd38aecdcdd814b69481fec681da7b79575118e1645'
    }
    'Arm64' {
        $asset = 'pycdc-aarch64-windows.exe'
        $sha256 = 'dedbcad191da24ed372128d48a35e932f7c2e7b1d8b299e965fddc00d07de2f1'
    }
    default { throw 'No Decompile++ package is configured for this architecture.' }
}

$decompiler = Join-Path $dependencies 'pycdc.exe'
if (-not (Test-Path -LiteralPath $decompiler) -or (Get-FileHash -LiteralPath $decompiler).Hash -ne $sha256) {
    $download = Join-Path $dependencies ("pycdc-" + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        Invoke-WebRequest "https://github.com/ejfkdev/pycdc/releases/download/v0.8.4/$asset" -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $sha256) { throw 'Decompile++ checksum mismatch.' }
        Move-Item -LiteralPath $download -Destination $decompiler -Force
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
    }
}
