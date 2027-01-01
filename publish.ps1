# Собирает готовую программу в artifacts\PhotoMarket. Нужны .NET 10 SDK и Visual Studio Build Tools с C++.
param([string]$Output = "$PSScriptRoot\artifacts\PhotoMarket")
$ErrorActionPreference = 'Stop'
# Компилятор Native AOT ищет линковщик через vswhere, которого обычно нет в PATH.
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
foreach ($project in 'PhotoMarket.App', 'PhotoMarket.Mcp') {
    dotnet publish "$PSScriptRoot\src\$project" -c Release -o $Output -nologo -v q
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
# Отладочные файлы библиотек AI программе не нужны.
Remove-Item "$Output\DirectML.Debug.*", "$Output\*.pdb", "$Output\onnxruntime.lib" -ErrorAction SilentlyContinue