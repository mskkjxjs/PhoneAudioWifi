param([string]$Phone='',[string]$Serial='')
$ErrorActionPreference='Stop'
if (!$Serial) {
    $phones=@(adb devices | Where-Object {$_ -match '^\S+\s+device\s*$'} | ForEach-Object {($_ -split '\s+')[0]})
    if($phones.Count -ne 1){throw 'Specify the paired phone with -Serial (see adb devices -l).'}
    $Serial=$phones[0]
}
$folder=Join-Path $env:LOCALAPPDATA 'PhoneAudioWifi'
New-Item -ItemType Directory -Force -Path $folder|Out-Null
$pair=adb -s $Serial shell content call --uri content://local.phoneaudio.wifi.setup --method pair
if ($LASTEXITCODE -ne 0 -or ($pair -join '') -notmatch 'key=([a-zA-Z0-9+/]{43}=)') {throw 'Cannot read pairing data from receiver'}
$key=$Matches[1]
if([Convert]::FromBase64String($key).Length -ne 32){throw 'Invalid link'}
[System.IO.File]::WriteAllText((Join-Path $folder 'link.key'),$key)
[System.IO.File]::WriteAllText((Join-Path $folder 'phone.txt'),$Phone)
"Paired. Automatic LAN discovery enabled."
