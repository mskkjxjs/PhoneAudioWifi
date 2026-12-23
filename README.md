# 耳机桥 WiFi · PhoneAudioWifi

把 Windows 上正在播放的声音通过局域网传到 Android 手机，再用手机连接的蓝牙耳机收听。电脑可以接网线，手机使用 Wi-Fi。日常使用无需 root、ADB 或云端账号。

**[下载 Windows 客户端](https://github.com/mskkjxjs/PhoneAudioWifi/releases/latest/download/PhoneAudioWifi.exe)**　·　**[下载 Android 安装包](https://github.com/mskkjxjs/PhoneAudioWifi/releases/latest/download/PhoneAudioWifi.apk)**　·　[发行说明与校验文件](https://github.com/mskkjxjs/PhoneAudioWifi/releases/latest)

<img src="docs/windows.png" alt="耳机桥 WiFi 的 Windows 控制窗口，显示手机接收电平、缓冲、传输音量和试听按钮" width="478">

## 使用条件

| 设备 | 要求 |
| --- | --- |
| 电脑 | Windows 11 x64，安装 [.NET 8 桌面运行时（x64）](https://dotnet.microsoft.com/download/dotnet/8.0) |
| 手机 | Android 16 或更新版本，已连接蓝牙耳机 |
| 网络 | 两端在可以互访的 IPv4 局域网内，支持 DHCP |

## 第一次连接

1. 在手机上安装 `PhoneAudioWifi.apk`，打开「耳机桥」，确认已开始接收。
2. 点击手机上的「配对新电脑」→「复制密钥」。用私密方式将密钥转到电脑，避免粘贴到公开聊天或问题报告中。
3. 运行 `PhoneAudioWifi.exe`，点「连接设置」，粘贴密钥。手机地址可以留空，点「保存并连接」。
4. 看到「已连接」后，先调低手机音量，点击电脑端「试听」。听到提示音后即可播放视频。

只想从耳机听声音时，可以将 **Windows 主音量** 静音，播放器或浏览器标签页需保持有声。主音量静音后，其他应用和系统提示音仍可能传到耳机。需要完全停止时请点「停止传输」。

再次使用时打开两端应用即可。电脑端收起到托盘后会继续传输。手机端使用前台服务接收声音，用完可以点击「停止接收」。

## 选择播放模式

| 手机端模式 | 适用情况 | 音量键调节 |
| --- | --- | --- |
| 视频 | 日常看视频，使用蓝牙媒体通道 | 媒体音量 |
| 通话音质 | 声音明显落后于画面时试用。使用耳机通话通道，音质和带宽会下降 | 通话音量 |
| 稳定 | Wi-Fi 波动、声音断续时增大缓冲 | 媒体音量 |

手机会记住上次选择。切换时可能短暂停声。部分耳机不支持通话音频，遇到这种情况可以切回「视频」。窗口里的毫秒数只表示接收缓冲，蓝牙编解码、系统播放和耳机本身还会增加延迟。

## 自动发现与重连

电脑会优先尝试上次成功的地址，失联时重新枚举网卡，通过局域网广播和组播寻找已配对的手机。手机会在 Wi-Fi 地址变化后重新绑定接收端口。电脑或手机的 DHCP 地址发生变化，通常无需修改设置或重新配对。

- **一直在查找手机**　检查手机是否在接收，访客网络、设备隔离和部分 VPN 会阻止互访。若仅广播或组播受限，可在「连接设置」填入手机首页的地址，已配对时密钥留空。
- **显示等待耳机**　检查手机的蓝牙媒体输出。应用会先确认蓝牙播放路径，耳机断开后暂停播放。
- **已连接但无声**　先点「试听」，再观察电脑上的接收电平。检查传输音量、手机音量、应用静音和受保护音频限制。
- **锁屏后停止**　检查手机是否允许耳机桥后台运行。部分系统的省电策略会暂停后台网络。

## 数据与配对

Windows 通过 WASAPI 进程回环读取应用音频，混合为 48 kHz、16 位单声道 PCM，每帧 10 毫秒。发现使用 UDP 39853，音频和播放反馈使用 UDP 39852。发现和音频数据包均使用 AES-GCM，音频只发往通过配对验证的手机。

两端不写入录音文件。Android 应用不请求麦克风权限。电脑端的配对密钥以本地文件保存在 `%LOCALAPPDATA%\PhoneAudioWifi`，请勿分享该目录。已授权的 ADB shell 可以读取配对密钥和切换模式，平时可以关闭无线调试。

## 从源码构建

使用 Windows PowerShell 或 PowerShell 7。Windows 端需要 .NET 8 SDK。Android 端需要 JDK 17、Android SDK Platform 36 和 Build-Tools 34.0.0。可使用 `JAVA_HOME` 和 `ANDROID_HOME` 指定工具目录。

```powershell
.\Build-Windows.ps1
.\Build-Android.ps1
```

输出文件位于 `app\`。Android 构建脚本会在首次运行时创建本地 APK 签名材料，请妥善备份。自行构建的 APK 使用自己的签名，无法直接覆盖签名不同的已安装版本。

如已授权 ADB，首次配对也可以使用 `.\Connect.ps1`。同时连接多台设备时，通过 `-Serial` 指定 `adb devices` 列出的目标。日常音频传输无需运行此脚本。

### 运行换址测试

```powershell
dotnet run --project .\tests\DhcpCases.csproj -c Release
```

测试通过本机回环地址、临时密钥和模拟音频检查过期地址、手机换址、电脑换址、双方换网段以及断网恢复。测试不会修改网卡配置。