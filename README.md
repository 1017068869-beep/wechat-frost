# 微信磨砂

只盖住微信那一扇窗口。鼠标移进去，磨砂消失，可以照常点。移开再盖上。免费。

它不进入微信，不读取聊天内容，也不上传任何东西。

## Mac

菜单栏上是一个划掉的眼睛，点开可以暂停或退出。

ChatGPT 里的 Codex 小宠物是一层透明悬浮窗。鼠标停在这层上时，仍按底下的窗口判断，不会因此把微信重新盖上。

需要 Apple 芯片的 Mac，系统是 macOS 15 或更新。

## 安装（Mac）

1. 下载 [微信磨砂.zip](微信磨砂.zip)，解压。把「微信磨砂」拖进「应用程序」。先不要双击。
2. 打开「终端」，粘贴下面这一行，回车：

```bash
xattr -dr com.apple.quarantine /Applications/微信磨砂.app
```

3. 再去「应用程序」里双击。菜单栏出现划掉的眼睛，就是在运行。
4. 菜单若写着「没找到微信窗口」：系统设置 → 隐私与安全性 → 屏幕录制，允许「微信磨砂」，退出再开一次。

系统若说这个 App「已损坏」，文件没有坏，是第 2 步还没做。

## Windows

下载 [wechat-frost-windows.zip](https://github.com/1017068869-beep/wechat-frost/releases/download/windows/wechat-frost-windows.zip)，解压，双击「微信磨砂.exe」。通知区域出现划掉的眼睛，就是在运行。`微信磨砂.exe.config` 要和 exe 放在同一层，不要只拷 exe。

需要 Windows 10 或 Windows 11。微信窗口要开着，缩在托盘里时没有东西可盖。

系统若弹出蓝色窗口说无法验证发布者：点「更多信息」，再点「仍要运行」。文件没有坏，只是没有购买代码签名证书。

## 源码

Mac 的全部程序是 `main.swift`。`打包公证.sh` 会在本机重新编出 `dist/微信磨砂.zip`。旁边如果已有正在运行的那一份，脚本不会覆盖它。

Windows 的源码在 `wechat-frost-windows/`。在该目录执行 `.\build.ps1`，用系统自带的编译器重新编出 exe，不用另装 .NET。
