const { app, BrowserWindow, shell, session } = require("electron");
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

const OFFLINE_HTML = `<!doctype html><meta charset="utf-8"><title>Perfo Cinema</title>
<body style="font-family:system-ui,sans-serif;display:grid;place-items:center;height:100vh;margin:0;background:#111;color:#eee">
<div style="text-align:center"><h2>Không kết nối được máy chủ</h2>
<p>Kiểm tra mạng rồi thử lại.</p>
<button style="padding:10px 20px;font-size:16px;cursor:pointer" onclick="location.href='${APP_URL}'">Thử lại</button></div></body>`;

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

function createWindow() {
  const win = new BrowserWindow({
    width: 1366,
    height: 860,
    minWidth: 1024,
    minHeight: 640,
    autoHideMenuBar: true,
    ...(HAS_ICON ? { icon: ICON_PATH } : {}),
    webPreferences: {
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
    },
  });

  win.webContents.setWindowOpenHandler(({ url }) => {
    if (isTrusted(url)) return { action: "allow" };
    openExternal(url);
    return { action: "deny" };
  });

  win.webContents.on("will-navigate", (event, url) => {
    if (url.startsWith("data:") || isTrusted(url)) return;
    event.preventDefault();
    openExternal(url);
  });

  win.webContents.on("did-fail-load", (_e, errorCode, _desc, _url, isMainFrame) => {
    if (!isMainFrame || errorCode === -3) return;
    win.loadURL("data:text/html;charset=utf-8," + encodeURIComponent(OFFLINE_HTML));
  });

  win.loadURL(APP_URL);
}

if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on("second-instance", () => {
    const [win] = BrowserWindow.getAllWindows();
    if (win) {
      if (win.isMinimized()) win.restore();
      win.focus();
    }
  });

  app.whenReady().then(() => {
    session.defaultSession.setPermissionRequestHandler((wc, permission, callback) => {
      callback(permission === "media" && wc.getURL().startsWith(APP_ORIGIN));
    });
    if (HAS_ICON && process.platform === "darwin") app.dock?.setIcon(ICON_PATH);
    createWindow();
    app.on("activate", () => {
      if (BrowserWindow.getAllWindows().length === 0) createWindow();
    });
  });

  app.on("window-all-closed", () => {
    if (process.platform !== "darwin") app.quit();
  });
}