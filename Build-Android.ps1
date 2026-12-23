param([string]$Sdk=$env:ANDROID_HOME,[string]$Jdk=$env:JAVA_HOME,[string]$BuildTools='34.0.0')
$ErrorActionPreference='Stop'
if (!$Sdk) { $Sdk=$env:ANDROID_SDK_ROOT }
if (!$Sdk) {
    $options=@((Join-Path $env:LOCALAPPDATA 'Android\Sdk'),(Join-Path $PSScriptRoot '..\android-sdk'))
    $Sdk=$options | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'platforms\android-36\android.jar') } | Select-Object -First 1
}
if (!$Jdk) {
    $javac=Get-Command 'javac.exe' -ErrorAction SilentlyContinue
    if ($javac) { $Jdk=Split-Path -Parent (Split-Path -Parent $javac.Source) }
}
if (!$Jdk) {
    $jdks=@(Get-ChildItem -LiteralPath (Split-Path -Parent $PSScriptRoot) -Directory -Filter 'jdk-17*' |
        Where-Object {Test-Path -LiteralPath (Join-Path $_.FullName 'bin\javac.exe')})
    if ($jdks.Count -eq 1) { $Jdk=$jdks[0].FullName }
}
if (!$Sdk -or !$Jdk) {throw 'Set ANDROID_HOME and JAVA_HOME or supply -Sdk and -Jdk.'}
$env:JAVA_HOME=$Jdk
$bt=Join-Path $Sdk "build-tools\$BuildTools"
$platform=Join-Path $Sdk 'platforms\android-36\android.jar'
foreach ($tool in @("$Jdk\bin\javac.exe","$Jdk\bin\keytool.exe","$bt\aapt2.exe","$bt\lib\d8.jar","$bt\lib\apksigner.jar",$platform)) {
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)){throw "Missing build dependency $tool"}
}
$out=Join-Path $PSScriptRoot 'obj\apk'
$src=Join-Path $PSScriptRoot 'android'
$store=Join-Path $env:LOCALAPPDATA 'PhoneAudioWifi'
$apk=Join-Path $PSScriptRoot 'app\PhoneAudioWifi.apk'
$classes=Join-Path $out ('classes-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
foreach ($dir in @($store,$out,$classes,"$out\gen","$out\dex","$PSScriptRoot\app")){ New-Item -ItemType Directory -Force -Path $dir | Out-Null }
function Confirm-BuildStage([string]$Stage) {if ($LASTEXITCODE) { throw "$Stage failed ($LASTEXITCODE)" }}
& "$bt\aapt2.exe" compile --dir "$src\res" -o "$out\compiled.zip"
Confirm-BuildStage 'resources'
& "$bt\aapt2.exe" link -o "$out\base.apk" -I $platform --manifest "$src\AndroidManifest.xml" --java "$out\gen" "$out\compiled.zip"
Confirm-BuildStage 'link'
$sources=@(Get-ChildItem -Path "$src\src","$out\gen" -Recurse -Filter '*.java' | ForEach-Object FullName)
& "$Jdk\bin\javac.exe" '-J-Duser.language=en' -encoding UTF-8 --release 11 -cp $platform -d $classes $sources
Confirm-BuildStage 'javac'
$cl=@(Get-ChildItem $classes -Recurse -Filter '*.class' | ForEach-Object FullName)
& "$Jdk\bin\java.exe" -cp "$bt\lib\d8.jar" com.android.tools.r8.D8 --release --min-api 34 --lib $platform --output "$out\dex" $cl
Confirm-BuildStage 'dex'
& "$Jdk\bin\jar.exe" uf "$out\base.apk" -C "$out\dex" classes.dex
Confirm-BuildStage 'pack'
& "$bt\zipalign.exe" -f 4 "$out\base.apk" "$out\aligned.apk"
Confirm-BuildStage 'zipalign'
$keystore=Join-Path $store 'signing.p12'
$passfile=Join-Path $store 'signing.txt'
if (-not (Test-Path $keystore)){
    $buf=New-Object Byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($buf)
    [System.IO.File]::WriteAllText($passfile,[Convert]::ToBase64String($buf))
    & "$Jdk\bin\keytool.exe" -genkeypair -alias earbridge -keyalg RSA -keysize 3072 -validity 9125 -keystore $keystore -storetype PKCS12 -storepass:file $passfile -dname 'CN=Local Phone Audio'
    Confirm-BuildStage 'keytool'
}
& "$Jdk\bin\java.exe" -jar "$bt\lib\apksigner.jar" sign --ks $keystore --ks-pass "file:$passfile" --out $apk "$out\aligned.apk"
Confirm-BuildStage 'sign'
& "$Jdk\bin\java.exe" -jar "$bt\lib\apksigner.jar" verify --verbose $apk
Confirm-BuildStage 'verify'
