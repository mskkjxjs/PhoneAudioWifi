$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    dotnet publish PhoneAudioWifi.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o "$PSScriptRoot\app" -v:minimal
    if ($LASTEXITCODE) { throw "dotnet publish failed" }
}
finally { Pop-Location }