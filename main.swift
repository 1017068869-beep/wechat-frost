import AppKit
import CoreGraphics

/// 只盖住微信自己的窗口。鼠标路径只读光标坐标，不安装事件拦截。
@main
enum WeChatFrostMain {
    static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.delegate = AppDelegate.shared
        app.run()
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    static let shared = AppDelegate()

    private var statusItem: NSStatusItem!
    private var pauseItem: NSMenuItem!
    private var stateItem: NSMenuItem!
    private var paused = false
    private var activity: NSObjectProtocol?
    private var geometryTimer: Timer?
    private var mouseTimer: Timer?
    private var trackingMotion = false
    private var motionQuietAt = Date.distantPast
    private var overlays: [CGWindowID: Overlay] = [:]
    private var cachedWindows: [ListedWindow] = []
    private var revealedIDs: Set<CGWindowID> = []
    private var liftingForScreenshot = false
    private var screenshotLiftUntil = Date.distantPast
    private let screenshotBundles = ["com.apple.screencaptureui", "com.apple.screenshot.launcher"]
    private let screenshotOwners: Set<String> = ["截屏", "Screenshot", "screencaptureui", "screencapture"]
    private var wechatPIDs: Set<pid_t> = []
    /// ChatGPT 里的 Codex 小宠物。窗口拥有者名是 ChatGPT，包名是 com.openai.codex。
    private var codexPIDs: Set<pid_t> = []
    private let myPID = ProcessInfo.processInfo.processIdentifier
    private let ignoredOwners: Set<String> = [
        "Window Server", "Dock", "程序坞", "Notification Center", "通知中心",
    ]

    func applicationDidFinishLaunching(_ notification: Notification) {
        if anotherInstanceIsRunning() {
            NSApp.terminate(nil)
            return
        }
        activity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiated, .latencyCritical],
            reason: "保持微信磨砂遮罩跟住窗口"
        )
        buildMenu()
        let center = NSWorkspace.shared.notificationCenter
        center.addObserver(self, selector: #selector(workspaceAppsChanged), name: NSWorkspace.didLaunchApplicationNotification, object: nil)
        center.addObserver(self, selector: #selector(workspaceAppsChanged), name: NSWorkspace.didTerminateApplicationNotification, object: nil)
        let mouse = Timer(timeInterval: 1.0 / 60.0, repeats: true) { [weak self] _ in
            self?.syncMouse()
        }
        mouse.tolerance = 0.002
        RunLoop.main.add(mouse, forMode: .common)
        mouseTimer = mouse
        setGeometryRate(fast: false)
        syncGeometry()
        syncMouse()
        log("started pid \(myPID)")
    }

    func applicationWillTerminate(_ notification: Notification) {
        for overlay in overlays.values {
            overlay.panel.orderOut(nil)
        }
        overlays.removeAll()
        if let activity {
            ProcessInfo.processInfo.endActivity(activity)
        }
    }

    private func anotherInstanceIsRunning() -> Bool {
        guard let bundleID = Bundle.main.bundleIdentifier else { return false }
        return NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
            .contains { $0.processIdentifier != myPID }
    }

    private func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = statusItem.button {
            button.image = NSImage(systemSymbolName: "eye.slash", accessibilityDescription: "微信磨砂")
            button.image?.isTemplate = true
        }
        let menu = NSMenu()
        stateItem = NSMenuItem(title: "正在查找微信", action: nil, keyEquivalent: "")
        stateItem.isEnabled = false
        menu.addItem(stateItem)
        pauseItem = NSMenuItem(title: "暂停", action: #selector(togglePause), keyEquivalent: "")
        pauseItem.target = self
        menu.addItem(pauseItem)
        menu.addItem(.separator())
        let quit = NSMenuItem(title: "退出", action: #selector(quit), keyEquivalent: "q")
        quit.target = self
        menu.addItem(quit)
        statusItem.menu = menu
    }

    @objc private func togglePause() {
        paused.toggle()
        pauseItem.title = paused ? "继续" : "暂停"
        let symbol = paused ? "eye" : "eye.slash"
        statusItem.button?.image = NSImage(systemSymbolName: symbol, accessibilityDescription: "微信磨砂")
        statusItem.button?.image?.isTemplate = true
        if paused {
            for overlay in overlays.values {
                overlay.panel.alphaValue = 0
            }
            stateItem.title = "已暂停"
        }
        log(paused ? "paused" : "resumed")
    }

    @objc private func quit() {
        NSApp.terminate(nil)
    }

    /// 窗口范围。静止时每 0.2 秒看一次，正在移动时每秒 30 次。不在鼠标计时器里调用。
    private func syncGeometry() {
        let list = listedWindows()
        cachedWindows = list
        guard let wechatPID = wechatProcessID() else {
            removeOverlays(keeping: [])
            if !paused { stateItem.title = "微信没在运行" }
            return
        }

        refreshWeChatPIDs(mainPID: wechatPID)
        refreshCodexPIDs()
        var seen = Set<CGWindowID>()
        var moved = false
        for window in list where wechatPIDs.contains(window.pid) && window.layer == 0 && window.alpha > 0.01 {
            guard window.rect.width >= 200, window.rect.height >= 160 else { continue }
            seen.insert(window.id)
            let overlay = overlays[window.id] ?? Overlay(wechatID: window.id, frame: window.rect)
            if overlays[window.id] == nil { moved = true }
            overlays[window.id] = overlay
            if !rectMatches(overlay.panel.frame, window.rect) {
                overlay.panel.setFrame(window.rect, display: true, animate: false)
                moved = true
            }
            if !paused && !frostIsSnapped(overlay, above: window.id, list: list) {
                overlay.panel.order(.above, relativeTo: Int(window.id))
            }
        }
        removeOverlays(keeping: seen)
        if moved {
            motionQuietAt = Date().addingTimeInterval(0.6)
            setGeometryRate(fast: true)
        } else if trackingMotion && Date() > motionQuietAt {
            setGeometryRate(fast: false)
        }
        if !paused { syncMouse() }
        if paused { return }
        if seen.isEmpty {
            stateItem.title = "没找到微信窗口"
        } else if liftingForScreenshot {
            stateItem.title = "正在截屏，遮罩已掀开"
        } else if !revealedIDs.isEmpty {
            stateItem.title = "鼠标在微信上，已掀开"
        } else {
            stateItem.title = "正在遮住微信"
        }
    }

    /// 系统截屏界面是一层盖住全屏的窗口。它不是微信，不能因此把磨砂盖回去。
    @objc private func workspaceAppsChanged(_ notification: Notification) {
        if Thread.isMainThread {
            syncMouse()
        } else {
            DispatchQueue.main.async { [weak self] in self?.syncMouse() }
        }
    }

    private func screenshotIsActive() -> Bool {
        for bundle in screenshotBundles {
            if !NSRunningApplication.runningApplications(withBundleIdentifier: bundle).isEmpty {
                return true
            }
        }
        for window in cachedWindows where window.alpha > 0.01 && screenshotOwners.contains(window.owner) {
            return true
        }
        return false
    }

    /// 只比较光标和上一轮记下的矩形。
    /// 鼠标在微信自己的弹窗、公众号窗口或输入法候选框上时，底下那扇微信窗口也保持掀开。
    /// Codex 小宠物是一块几乎全透明的悬浮层，不参与这个判断。
    private func syncMouse() {
        guard !paused else { return }
        let shot = screenshotIsActive()
        if shot {
            screenshotLiftUntil = Date().addingTimeInterval(0.4)
        }
        if shot || Date() < screenshotLiftUntil {
            if !liftingForScreenshot { log("screenshot lift") }
            liftingForScreenshot = true
            for (_, overlay) in overlays where overlay.panel.alphaValue != 0 {
                overlay.panel.alphaValue = 0
            }
            revealedIDs = Set(overlays.keys)
            return
        }
        if liftingForScreenshot { log("screenshot restore") }
        liftingForScreenshot = false
        let point = NSEvent.mouseLocation
        let hit = frontWindow(at: point)
        let wechatActive = NSWorkspace.shared.frontmostApplication
            .map { wechatPIDs.contains($0.processIdentifier) } ?? false
        let hitIsWeChat = hit.map { wechatPIDs.contains($0.pid) } ?? false
        let hitIsIME = hit.map(isInputMethod) ?? false
        let interacting = hitIsWeChat || (wechatActive && hitIsIME)

        var reveal = Set<CGWindowID>()
        if interacting {
            var containing: [(id: CGWindowID, index: Int, rect: CGRect)] = []
            for (index, window) in cachedWindows.enumerated() where overlays[window.id] != nil && window.rect.contains(point) {
                containing.append((window.id, index, window.rect))
            }
            if containing.isEmpty && (hitIsIME || hitIsWeChat) {
                if let frontmost = cachedWindows.enumerated().first(where: { overlays[$0.element.id] != nil }) {
                    containing.append((frontmost.element.id, frontmost.offset, frontmost.element.rect))
                }
            }
            if let anchor = containing.min(by: { $0.index < $1.index }) {
                reveal.insert(anchor.id)
                for item in containing { reveal.insert(item.id) }
                for (index, window) in cachedWindows.enumerated() where index < anchor.index && overlays[window.id] != nil {
                    if window.rect.intersects(anchor.rect) {
                        reveal.insert(window.id)
                    }
                }
            }
        }

        for (id, overlay) in overlays {
            let alpha: CGFloat = reveal.contains(id) ? 0 : 1
            if overlay.panel.alphaValue != alpha {
                overlay.panel.alphaValue = alpha
            }
        }
        revealedIDs = reveal
    }

    /// 遮罩应紧贴自己的那扇窗。转发框、公众号窗口若夹在中间，就把遮罩收回去，避免盖住它们。
    private func frostIsSnapped(_ overlay: Overlay, above target: CGWindowID, list: [ListedWindow]) -> Bool {
        let frostID = CGWindowID(overlay.panel.windowNumber)
        guard let frostIndex = list.firstIndex(where: { $0.id == frostID }),
              let targetIndex = list.firstIndex(where: { $0.id == target }),
              frostIndex < targetIndex else { return false }
        for index in (frostIndex + 1)..<targetIndex where list[index].pid != myPID {
            return false
        }
        return true
    }

    private func frontWindow(at point: CGPoint) -> ListedWindow? {
        for window in cachedWindows {
            if window.pid == myPID || window.alpha <= 0.01 || ignoredOwners.contains(window.owner) {
                continue
            }
            if window.layer >= 1_000_000 { continue }
            if isCodexPet(window) { continue }
            if window.rect.contains(point) { return window }
        }
        return nil
    }

    /// kCGFloatingWindowLevel。小宠物用这个层级铺在普通窗口上面。
    private let codexPetLayer = 3

    /// 铺满一整块屏幕的那扇几乎全透明，宠物本体是另一小块。两者都不是用户拿来挡住微信的窗口。
    private func isCodexPet(_ window: ListedWindow) -> Bool {
        guard window.layer == codexPetLayer else { return false }
        if codexPIDs.contains(window.pid) { return true }
        return window.owner == "ChatGPT" || window.owner == "Codex"
    }

    private func refreshCodexPIDs() {
        var ids = Set<pid_t>()
        for app in NSWorkspace.shared.runningApplications where app.bundleIdentifier == "com.openai.codex" {
            ids.insert(app.processIdentifier)
        }
        codexPIDs = ids
    }

    private func isInputMethod(_ window: ListedWindow) -> Bool {
        let owner = window.owner
        if owner.contains("输入法") || owner.contains("Input Method") { return true }
        let names: Set<String> = [
            "TextInputMenuAgent", "SCIM", "简体中文", "简体拼音", "中文输入法",
            "搜狗输入法", "SogouInput", "百度输入法", "QQ输入法",
            "鼠须管", "Squirrel", "WeType", "微信键盘", "CursorUIViewService",
        ]
        return names.contains(owner)
    }

    private func refreshWeChatPIDs(mainPID: pid_t) {
        var ids: Set<pid_t> = [mainPID]
        for app in NSWorkspace.shared.runningApplications {
            let path = app.bundleURL?.path ?? ""
            if app.bundleIdentifier == "com.tencent.xinWeChat" || path.contains("/WeChat.app/") || path.hasSuffix("/WeChat.app") {
                ids.insert(app.processIdentifier)
            }
        }
        wechatPIDs = ids
    }

    private func setGeometryRate(fast: Bool) {
        if geometryTimer != nil && trackingMotion == fast { return }
        trackingMotion = fast
        geometryTimer?.invalidate()
        let timer = Timer(timeInterval: fast ? 1.0 / 30.0 : 0.2, repeats: true) { [weak self] _ in
            self?.syncGeometry()
        }
        timer.tolerance = fast ? 0.008 : 0.05
        RunLoop.main.add(timer, forMode: .common)
        geometryTimer = timer
    }

    private func removeOverlays(keeping seen: Set<CGWindowID>) {
        for id in overlays.keys where !seen.contains(id) {
            overlays[id]?.panel.orderOut(nil)
            overlays.removeValue(forKey: id)
            log("removed window \(id)")
        }
    }

    private func wechatProcessID() -> pid_t? {
        let apps = NSRunningApplication.runningApplications(withBundleIdentifier: "com.tencent.xinWeChat")
        let app = apps.first { $0.activationPolicy == .regular } ?? apps.first
        return app?.processIdentifier
    }

    private func listedWindows() -> [ListedWindow] {
        guard let raw = CGWindowListCopyWindowInfo(
            [.optionOnScreenOnly, .excludeDesktopElements],
            kCGNullWindowID
        ) as? [[String: Any]] else { return [] }
        let primaryHeight = NSScreen.screens.first?.frame.height ?? 0
        var result: [ListedWindow] = []
        result.reserveCapacity(raw.count)
        for info in raw {
            guard
                let pid = (info[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value,
                let layer = (info[kCGWindowLayer as String] as? NSNumber)?.intValue,
                let number = (info[kCGWindowNumber as String] as? NSNumber)?.uint32Value,
                let bounds = info[kCGWindowBounds as String] as? [String: Any],
                let x = (bounds["X"] as? NSNumber)?.doubleValue,
                let y = (bounds["Y"] as? NSNumber)?.doubleValue,
                let width = (bounds["Width"] as? NSNumber)?.doubleValue,
                let height = (bounds["Height"] as? NSNumber)?.doubleValue
            else { continue }
            let alpha = CGFloat((info[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1)
            let rect = CGRect(
                x: x,
                y: primaryHeight - y - height,
                width: width,
                height: height
            )
            result.append(ListedWindow(
                id: number,
                pid: pid,
                layer: layer,
                alpha: alpha,
                rect: rect,
                owner: info[kCGWindowOwnerName as String] as? String ?? ""
            ))
        }
        return result
    }

    private func rectMatches(_ a: CGRect, _ b: CGRect) -> Bool {
        abs(a.minX - b.minX) < 0.5
            && abs(a.minY - b.minY) < 0.5
            && abs(a.width - b.width) < 0.5
            && abs(a.height - b.height) < 0.5
    }

    private func log(_ message: String) {
        let line = "\(ISO8601DateFormatter().string(from: Date())) \(message)\n"
        let url = URL(fileURLWithPath: "/tmp/wechat-frost.log")
        if let handle = try? FileHandle(forWritingTo: url) {
            handle.seekToEndOfFile()
            handle.write(Data(line.utf8))
            try? handle.close()
        } else {
            try? Data(line.utf8).write(to: url)
        }
    }
}

private struct ListedWindow {
    var id: CGWindowID
    var pid: pid_t
    var layer: Int
    var alpha: CGFloat
    var rect: CGRect
    var owner: String
}

private final class Overlay {
    /// 从微信窗口四角的透明像素量到的半径，四个角一致。
    static let cornerRadius: CGFloat = 8
    let panel: NSPanel

    init(wechatID: CGWindowID, frame: CGRect) {
        let effect = NSVisualEffectView(frame: CGRect(origin: .zero, size: frame.size))
        effect.material = .hudWindow
        effect.blendingMode = .behindWindow
        effect.state = .active
        effect.autoresizingMask = [.width, .height]
        effect.maskImage = Overlay.cornerMask

        let panel = NSPanel(
            contentRect: frame,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.hidesOnDeactivate = false
        panel.becomesKeyOnlyIfNeeded = true
        panel.isFloatingPanel = false
        panel.isMovable = false
        panel.isRestorable = false
        panel.isExcludedFromWindowsMenu = true
        panel.animationBehavior = .none
        panel.level = NSWindow.Level(rawValue: Int(CGWindowLevelForKey(.normalWindow)))
        panel.collectionBehavior = [.ignoresCycle, .fullScreenAuxiliary]
        panel.contentView = effect
        panel.alphaValue = 1
        panel.order(.above, relativeTo: Int(wechatID))
        self.panel = panel
    }

    /// 小图只画四个圆角，中间用 capInsets 拉伸，窗口变大时半径不变。
    private static let cornerMask: NSImage = {
        let radius = cornerRadius
        let side = radius * 2 + 1
        let size = NSSize(width: side, height: side)
        let image = NSImage(size: size)
        image.lockFocus()
        NSColor.black.setFill()
        NSBezierPath(roundedRect: NSRect(origin: .zero, size: size), xRadius: radius, yRadius: radius).fill()
        image.unlockFocus()
        image.capInsets = NSEdgeInsets(top: radius, left: radius, bottom: radius, right: radius)
        image.resizingMode = .stretch
        return image
    }()
}
