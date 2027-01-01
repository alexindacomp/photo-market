# Builds the finished program into artifacts\PhotoMarket. Needs the .NET 10 SDK and Visual Studio Build Tools with C++.
param([string]$Output = "$PSScriptRoot\artifacts\PhotoMarket")
$ErrorActionPreference = 'Stop'
# The Native AOT compiler finds the linker through vswhere, which is usually not in PATH.
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
foreach ($project in 'PhotoMarket.App', 'PhotoMarket.Mcp') {
    dotnet publish "$PSScriptRoot\src\$project" -c Release -o $Output -nologo -v q
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
# The program does not need the debug files of the AI libraries.
Remove-Item "$Output\DirectML.Debug.*", "$Output\*.pdb", "$Output\onnxruntime.lib" -ErrorAction SilentlyContinue