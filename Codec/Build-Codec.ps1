$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'src'
$dependencies = Join-Path $PSScriptRoot '.deps'
$engine = Join-Path $dependencies 'neoxtractor'
& (Join-Path $PSScriptRoot 'Setup-Codec.ps1')
$python = Join-Path $dependencies 'python/Scripts/python.exe'

$build = Join-Path $PSScriptRoot 'build'
$setup = @(
    '--noconfirm', '--onefile', '--console', '--noupx'
    '--name', 'NeoXCodec'
    '--paths', $source
    '--paths', $engine
    '--specpath', $build
    '--workpath', $build
    '--distpath', (Join-Path $PSScriptRoot 'bin')
    '--collect-submodules', 'bitstring'
    '--collect-submodules', 'xdis'
    '--add-data', "${source}/idv-opcode-map.json:."
    '--add-data', "${source}/onmyoji-opcode-map.json:."
    '--add-data', "${engine}/id5mapping/paths/path_index.bin:id5mapping/paths"
    '--add-data', "${engine}/id5mapping/wwise/wwise_event_hash_index.bin:id5mapping/wwise"
    '--add-data', "${engine}/core/wem/data/packed_codebooks_aoTuV_603.bin:core/wem/data"
    '--add-binary', "${dependencies}/pycdc.exe:.decompiler"
    (Join-Path $source 'worker.py')
)
& $python -m PyInstaller @setup
if ($LASTEXITCODE -ne 0) { throw 'NeoX codec build failed.' }
Copy-Item -LiteralPath "$engine/LICENSE" -Destination (Join-Path $PSScriptRoot 'bin/NeoXtractor-LICENSE.txt')
Copy-Item -LiteralPath "$engine/core/wem/LICENSE.ww2ogg.md" -Destination (Join-Path $PSScriptRoot 'bin/ww2ogg-LICENSE.md')
