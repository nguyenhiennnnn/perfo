const {
  app,
  BrowserWindow,
  WebContentsView,
  Menu,
  ipcMain,
  nativeTheme,
  shell,
  session,
} = require("electron");
const fs = require("fs");
const path = require("path");

const APP_URL = (process.env.PERFO_URL || "https://cinema-web-g1ky.onrender.com").replace(/\/+$/, "");
const APP_ORIGIN = new URL(APP_URL).origin;
const ICON_PATH = [
  path.join(__dirname, "build", "icon.png"),
  ...(process.platform !== "win32" && process.resourcesPath
    ? [path.join(process.resourcesPath, "icon.png")]
    : []),
].find((p) => fs.existsSync(p));
const HAS_ICON = Boolean(ICON_PATH);
const TRUSTED_POPUP_ORIGINS = new Set(["https://accounts.google.com"]);
const TOOLBAR_HEIGHT = 44;
const IS_MAC = process.platform === "darwin";

const OFFLINE_HTML = `<!doctype html><meta charset="utf-8"><title>Perfo Cinema</title>
<body style="font-family:system-ui,sans-serif;display:grid;place-items:center;height:100vh;margin:0;background:#111;color:#eee">
<div style="text-align:center"><h2>Không kết nối được máy chủ</h2>
<p>Kiểm tra mạng rồi thử lại.</p>
<button style="padding:10px 20px;font-size:16px;cursor:pointer" onclick="location.href='${APP_URL}'">Thử lại</button></div></body>`;

let mainWindow = null;
let toolbarView = null;
let contentView = null;

function openExternal(url) {
  try {
    const { protocol } = new URL(url);
    if (protocol === "https:" || protocol === "http:") shell.openExternal(url);
  } catch {}
}

function isTrusted(url) {
  try {
    const { origin } = new URL(url);
    return origin === APP_ORIGIN || TRUSTED_POPUP_ORIGINS.has(origin);
  } catch {
    return false;
  }
}

const nav = {
  history: () => contentView?.webContents.navigationHistory,
  canGoBack: () => Boolean(nav.history()?.canGoBack()),
  canGoForward: () => Boolean(nav.history()?.canGoForward()),
  back() {
    if (nav.canGoBack()) nav.history().goBack();
  },
  forward() {
    if (nav.canGoForward()) nav.history().goForward();
  },
  reload() {
    const wc = contentView?.webContents;
    if (!wc) return;
    if (wc.getURL().startsWith("data:")) wc.loadURL(APP_URL);
    else wc.reload();
  },
  hardReload() {
    const wc = contentView?.webContents;
    if (!wc) return;
    if (wc.getURL().startsWith("data:")) wc.loadURL(APP_URL);
    else wc.reloadIgnoringCache();
  },
  home() {
    contentView?.webContents.loadURL(APP_URL);
  },
};

function displayUrl(url) {
  if (!url || url.startsWith("data:")) return "";
  try {
    const u = new URL(url);
    return u.host + u.pathname + u.search;
  } catch {
    return url;
  }
}

function pushNavState() {
  if (!toolbarView || toolbarView.webContents.isDestroyed()) return;
  const wc = contentView.webContents;
  toolbarView.webContents.send("nav:state", {
    canGoBack: nav.canGoBack(),
    canGoForward: nav.canGoForward(),
    loading: wc.isLoading(),
    displayUrl: displayUrl(wc.getURL()),
  });
}

ipcMain.on("nav:action", (event, name) => {
  if (!toolbarView || event.sender !== toolbarView.webContents) return;
  if (["back", "forward", "reload", "hardReload", "home"].includes(name)) nav[name]();
});

function buildMenu() {
  const template = [
    ...(IS_MAC ? [{ role: "appMenu" }] : []),
    { role: "editMenu" },
    {
      label: "Điều hướng",
      submenu: [
        {
          label: "Quay lại",
          accelerator: IS_MAC ? "Cmd+[" : "Alt+Left",
          click: () => nav.back(),
        },
        {
          label: "Tiến tới",
          accelerator: IS_MAC ? "Cmd+]" : "Alt+Right",
          click: () => nav.forward(),
        },
        { type: "separator" },
        { label: "Tải lại", accelerator: "CmdOrCtrl+R", click: () => nav.reload() },
        {
          label: "Tải lại (bỏ qua bộ nhớ đệm)",
          accelerator: "CmdOrCtrl+Shift+R",
          click: () => nav.hardReload(),
        },
        { type: "separator" },
        { label: "Trang chủ", accelerator: "CmdOrCtrl+Home", click: () => nav.home() },
      ],
    },
    {
      label: "Hiển thị",
      submenu: [
        { role: "resetZoom", label: "Kích thước thực" },
        { role: "zoomIn", label: "Phóng to" },
        { role: "zoomOut", label: "Thu nhỏ" },
        { type: "separator" },
        { role: "togglefullscreen", label: "Toàn màn hình" },
        { type: "separator" },
        {
          label: "Công cụ nhà phát triển",
          accelerator: IS_MAC ? "Alt+Cmd+I" : "Ctrl+Shift+I",
          click: () => contentView?.webContents.toggleDevTools(),
        },
      ],
    },
    { role: "windowMenu" },
  ];
  Menu.setApplicationMenu(Menu.buildFromTemplate(template));
}

function attachContentShortcuts(wc) {
  wc.on("before-input-event", (event, input) => {
    if (input.type !== "keyDown") return;
    if (input.key === "F5" && !input.control && !input.meta) {
      event.preventDefault();
      if (input.shift) nav.hardReload();
      else nav.reload();
    } else if (input.key === "F12") {
      event.preventDefault();
      wc.toggleDevTools();
    }
  });
}

function attachContextMenu(wc) {
  wc.on("context-menu", (_event, params) => {
    const items = [];
    if (params.isEditable) {
      items.push(
        { role: "cut", label: "Cắt" },
        { role: "copy", label: "Sao chép" },
        { role: "paste", label: "Dán" },
        { type: "separator" },
      );
    } else if (params.selectionText) {
      items.push({ role: "copy", label: "Sao chép" }, { type: "separator" });
    }
    items.push(
      { label: "Quay lại", enabled: nav.canGoBack(), click: () => nav.back() },
      { label: "Tiến tới", enabled: nav.canGoForward(), click: () => nav.forward() },
      { label: "Tải lại", click: () => nav.reload() },
    );
    Menu.buildFromTemplate(items).popup({ window: mainWindow });
  });
}

function layoutViews() {
  if (!mainWindow || mainWindow.isDestroyed()) return;
  const { width, height } = mainWindow.getContentBounds();
  const showToolbar = !mainWindow.isFullScreen();
  const top = showToolbar ? TOOLBAR_HEIGHT : 0;
  toolbarView.setVisible(showToolbar);
  toolbarView.setBounds({ x: 0, y: 0, width, height: TOOLBAR_HEIGHT });
  contentView.setBounds({ x: 0, y: top, width, height: Math.max(0, height - top) });
}

function createWindow() {
  const win = new BrowserWindow({
    width: 1366,
    height: 860,
    minWidth: 1024,
    minHeight: 640,
    autoHideMenuBar: true,
    backgroundColor: nativeTheme.shouldUseDarkColors ? "#1c1515" : "#f4efe9",
    ...(HAS_ICON ? { icon: ICON_PATH } : {}),
  });
  mainWindow = win;

  contentView = new WebContentsView({
    webPreferences: { contextIsolation: true, nodeIntegration: false, sandbox: true },
  });
  toolbarView = new WebContentsView({
    webPreferences: {
      preload: path.join(__dirname, "toolbar-preload.js"),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
    },
  });
  win.contentView.addChildView(contentView);
  win.contentView.addChildView(toolbarView);
  layoutViews();
  for (const evt of ["resize", "maximize", "unmaximize", "enter-full-screen", "leave-full-screen"]) {
    win.on(evt, layoutViews);
  }

  const wc = contentView.webContents;

  wc.setWindowOpenHandler(({ url }) => {
    if (isTrusted(url)) return { action: "allow" };
    openExternal(url);
    return { action: "deny" };
  });

  wc.on("will-navigate", (event, url) => {
    if (url.startsWith("data:") || isTrusted(url)) return;
    event.preventDefault();
    openExternal(url);
  });

  wc.on("did-fail-load", (_e, errorCode, _desc, _url, isMainFrame) => {
    if (!isMainFrame || errorCode === -3) return;
    wc.loadURL("data:text/html;charset=utf-8," + encodeURIComponent(OFFLINE_HTML));
  });

  for (const evt of [
    "did-start-loading",
    "did-stop-loading",
    "did-navigate",
    "did-navigate-in-page",
    "did-frame-finish-load",
  ]) {
    wc.on(evt, pushNavState);
  }
  wc.on("page-title-updated", (_e, title) => {
    if (!win.isDestroyed()) win.setTitle(title);
  });

  attachContentShortcuts(wc);
  attachContextMenu(wc);

  win.on("app-command", (_e, command) => {
    if (command === "browser-backward") nav.back();
    else if (command === "browser-forward") nav.forward();
  });
  win.on("swipe", (_e, direction) => {
    if (direction === "left") nav.back();
    else if (direction === "right") nav.forward();
  });

  toolbarView.webContents.once("did-finish-load", pushNavState);
  toolbarView.webContents.loadFile(path.join(__dirname, "toolbar.html"));
  wc.loadURL(APP_URL);

  win.on("closed", () => {
    mainWindow = null;
    toolbarView = null;
    contentView = null;
  });
}

if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on("second-instance", () => {
    if (mainWindow) {
      if (mainWindow.isMinimized()) mainWindow.restore();
      mainWindow.focus();
    }
  });

  app.whenReady().then(() => {
    session.defaultSession.setPermissionRequestHandler((wc, permission, callback) => {
      callback(permission === "media" && wc.getURL().startsWith(APP_ORIGIN));
    });
    if (HAS_ICON && IS_MAC) app.dock?.setIcon(ICON_PATH);
    buildMenu();
    createWindow();
    app.on("activate", () => {
      if (BrowserWindow.getAllWindows().length === 0) createWindow();
    });
  });

  app.on("window-all-closed", () => {
    if (!IS_MAC) app.quit();
  });
}
