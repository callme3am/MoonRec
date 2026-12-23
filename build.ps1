# Собирает MoonRec.exe компилятором, который уже есть в Windows. Ничего не скачивает.
param([string]$Out = (Join-Path $PSScriptRoot 'MoonRec.exe'))
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$ico = Join-Path $src 'app.ico'
$common = '/nologo', '/optimize+', '/unsafe+', '/platform:x64', '/codepage:65001', '/warn:3',
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll'
$files = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }

if (-not (Test-Path $ico)) {
    # значок рисует сам код программы
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('moonrec' + [guid]::NewGuid().ToString('N') + '.dll')
    & $csc $common /target:library "/out:$tmp" $files
    if ($LASTEXITCODE) { throw 'Сборка не удалась' }
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($tmp)).GetType('MoonRec.Look').GetMethod('SaveIcon', $flags).Invoke($null, @([string]$ico))
    Remove-Item $tmp
}
& $csc $common /target:winexe "/out:$Out" "/win32icon:$ico" "/win32manifest:$(Join-Path $src 'app.manifest')" $files
if ($LASTEXITCODE) { throw 'Сборка не удалась' }
"Готово: $Out, $([Math]::Round((Get-Item $Out).Length / 1KB)) КБ"
