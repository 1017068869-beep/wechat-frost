# 微信磨砂

只盖住微信那一扇窗口。鼠标移进去，磨砂消失，可以照常点。移开再盖上。免费。

它不进入微信，不读取聊天内容，也不上传任何东西。鼠标路径只读光标坐标，不安装事件拦截。

## 行为

- 只遮住微信自己的窗口。窗口缩进托盘或 Dock 时没有东西可盖，把主窗口打开就会盖上。
- 鼠标进入被盖住的窗口时，磨砂让开，可以照常点击。移开后再盖上。
- 菜单可以暂停或退出。已经在运行时再开一次不会启动第二个。
- 系统截图时会暂时让开，避免把磨砂拍进截图。

Mac 上，ChatGPT 里的 Codex 小宠物是一层透明悬浮窗。鼠标停在这层上时，仍按底下的窗口判断，不会因此把微信重新盖上。

## 下载

### macOS

需要 Apple 芯片，macOS 15 或更新。

1. 下载 [微信磨砂.dmg](https://github.com/1017068869-beep/wechat-frost/releases/download/macos/wechat-frost-macos.dmg)，双击打开，把「微信磨砂」拖到右侧的「应用程序」文件夹。也可以下载 [ZIP 版](release/微信磨砂.zip)，解压后拖入「应用程序」。
2. 从「应用程序」打开「微信磨砂」。菜单栏出现划掉的眼睛，就是在运行。点开可以暂停或退出。
3. 如果菜单显示「没找到微信窗口」，先打开微信主窗口。仍未找到时，去「系统设置 → 隐私与安全性 → 屏幕录制」允许「微信磨砂」，退出后再打开。

Mac 版使用本地临时签名，未经 Apple 公证，首次打开时系统可能会拦截。可在 [macOS 发布页](https://github.com/1017068869-beep/wechat-frost/releases/tag/macos) 核对 DMG 的 SHA-256。确认来源和文件完整性后，如需移除这个应用的下载隔离标记，请在终端执行以下命令，再打开应用。

```bash
xattr -dr com.apple.quarantine /Applications/微信磨砂.app
```

### Windows

需要 Windows 10 1803 或更新，含 Windows 11。不需要管理员。

下载 [wechat-frost-windows.zip](https://github.com/1017068869-beep/wechat-frost/releases/download/windows/wechat-frost-windows.zip)，解压，双击「微信磨砂.exe」。通知区域出现划掉的眼睛，就是在运行。右键可以暂停或退出。

`微信磨砂.exe.config` 要和 exe 放在同一层，不要只拷 exe。

微信 4（`Weixin.exe`）和旧版（`WeChat.exe`）都可以。窗口缩在托盘里时没有东西可盖。

系统若弹出蓝色窗口说无法验证发布者：点「更多信息」，再点「仍要运行」。文件没有坏，只是没有购买代码签名证书。

## 从源码构建

### macOS

源码在 `macos/`。在仓库根目录执行：

```bash
macos/package.sh
```

脚本用系统自带的 `swiftc` 编出 `macos/dist/微信磨砂.app`，并打成 `macos/dist/微信磨砂.zip`。它只写 `macos/dist/`，不会覆盖「应用程序」里正在用的那一份。

设置了 `SIGN_ID` 时，改为 Developer ID 签名、公证、钉票据。私钥和 App 专用密码只留在钥匙串里。

### Windows

源码在 `windows/`。用系统自带的 C# 编译器，不用另装 .NET。在该目录打开 PowerShell：

```powershell
.\build.ps1
```

产物是 `windows\dist\微信磨砂.exe`，同目录会有一份 `微信磨砂.exe.config`。

## 目录

```
.
├── macos/                  Mac 源码与打包
│   ├── main.swift          全部程序
│   ├── Info.plist
│   └── package.sh          编译、签名、公证
├── windows/                Windows 源码与编译
│   ├── Program.cs          全部程序
│   ├── app.config          每显示器 DPI
│   ├── app.manifest
│   └── build.ps1
├── release/
│   └── 微信磨砂.zip         可直接安装的 Mac 包
├── LICENSE
└── README.md
```

Windows 的可执行文件不进仓库，放在 [Releases](https://github.com/1017068869-beep/wechat-frost/releases/download/windows/wechat-frost-windows.zip)。`dist/` 是本地编译产物，已忽略。

## 排查

菜单若写着「没找到微信窗口」，先把微信主窗口打开。Mac 上还要确认已经允许屏幕录制。

日志：Mac 写在 `/tmp/wechat-frost.log`，Windows 写在 `%TEMP%\wechat-frost.log`。

## 许可

[MIT](LICENSE)
