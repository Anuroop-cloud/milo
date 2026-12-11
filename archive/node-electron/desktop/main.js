// Milo desktop pet — a transparent, frameless, always-on-top window.
//   cd desktop && npm install && npm start
// It runs the Claude Code bridge itself (or joins one already running), says hi when it
// starts, and again when you unlock or wake the laptop.
const { app, BrowserWindow, Tray, Menu, nativeImage, ipcMain, screen, powerMonitor, shell } = require('electron');
const path = require('node:path');
const fs = require('node:fs');
const { pathToFileURL } = require('node:url');

const PORT = Number(process.env.MILO_PORT || 4317);
const W = 220, H = 310;   // tall enough that a 90px hop never clips
const OUTFITS = ['none', 'party', 'gradcap', 'headphones', 'crown', 'beanie', 'chef'];

// small settings file in %APPDATA%\milo-desktop\settings.json
const settingsPath = () => path.join(app.getPath('userData'), 'settings.json');
const defaults = JSON.parse(fs.readFileSync(path.join(__dirname, 'config.json'), 'utf8'));
let settings = { ...defaults };
function loadSettings() { try { settings = { ...defaults, ...JSON.parse(fs.readFileSync(settingsPath(), 'utf8')) }; } catch { /* first run */ } }
let saveTimer;
function saveSettings() { clearTimeout(saveTimer); saveTimer = setTimeout(() => { try { fs.writeFileSync(settingsPath(), JSON.stringify(settings, null, 2)); } catch { /* not fatal */ } }, 400); }

let win, tray;
const send = (cmd, arg) => win && !win.isDestroyed() && win.webContents.send('milo:cmd', cmd, arg);
const greeting = () => (settings.name ? `hi ${settings.name}!` : 'hi!');

// One Milo at a time: launching again just makes the existing one say hi.
if (!app.requestSingleInstanceLock()) app.quit();
app.on('second-instance', () => { win?.show(); send('greet', greeting()); });

// Start-at-login. Unpackaged (npm start) we must register electron.exe *plus* this folder as the argument.
const loginItem = () => (app.isPackaged ? {} : { path: process.execPath, args: [path.resolve(app.getAppPath())] });

function onScreen(x, y) {
  return screen.getAllDisplays().some(({ workArea: a }) => x > a.x - W / 2 && x < a.x + a.width - W / 2 && y > a.y - H / 2 && y < a.y + a.height - H / 2);
}

function createWindow() {
  const { workArea } = screen.getPrimaryDisplay();
  let { x, y } = settings.position || {};
  if (typeof x !== 'number' || typeof y !== 'number' || !onScreen(x, y)) {
    x = workArea.x + workArea.width - W - 24; y = workArea.y + workArea.height - H - 12;   // bottom-right, above the taskbar
  }
  win = new BrowserWindow({
    width: W, height: H, x, y,
    frame: false, transparent: true, backgroundColor: '#00000000', hasShadow: false,
    resizable: false, maximizable: false, fullscreenable: false, skipTaskbar: true,
    alwaysOnTop: settings.alwaysOnTop,
    webPreferences: { preload: path.join(__dirname, 'preload.js'), contextIsolation: true, nodeIntegration: false, sandbox: true },
  });
  if (settings.alwaysOnTop) win.setAlwaysOnTop(true, 'floating');

  // The page is local only; never let it navigate away or open windows.
  win.webContents.on('will-navigate', (e) => e.preventDefault());
  win.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));

  const url = `http://127.0.0.1:${PORT}/?desktop=1&size=170&outfit=${encodeURIComponent(settings.outfit)}&greet=${encodeURIComponent(greeting())}`;
  win.loadURL(url);
  // if the bridge isn't up yet, keep trying
  win.webContents.on('did-fail-load', () => setTimeout(() => !win.isDestroyed() && win.loadURL(url), 1000));
}

ipcMain.on('milo:moveBy', (e, dx, dy) => {
  if (!win || e.sender !== win.webContents || !Number.isFinite(dx) || !Number.isFinite(dy)) return;
  const [x, y] = win.getPosition();
  const nx = Math.round(x + Math.max(-500, Math.min(500, dx))), ny = Math.round(y + Math.max(-500, Math.min(500, dy)));
  win.setPosition(nx, ny);
  settings.position = { x: nx, y: ny }; saveSettings();
});

function buildTray() {
  // Windows trays need a raster icon: icon.png is a 32×32 Milo face that ships next to this file.
  tray = new Tray(nativeImage.createFromPath(path.join(__dirname, 'icon.png')));
  tray.setToolTip('Milo');
  tray.on('click', () => { win.isVisible() ? win.hide() : (win.show(), send('greet', greeting())); });
  refreshMenu();
}

function refreshMenu() {
  const login = app.getLoginItemSettings(loginItem()).openAtLogin;
  tray.setContextMenu(Menu.buildFromTemplate([
    { label: 'Say hi', click: () => { win.show(); send('greet', greeting()); } },
    { label: 'Dance', click: () => send('play', 'dance') },
    { label: 'Sleep', click: () => send('state', 'sleep') },
    { label: 'Outfit', submenu: OUTFITS.map((o) => ({ label: o === 'none' ? 'No hat' : o[0].toUpperCase() + o.slice(1), type: 'radio', checked: settings.outfit === o,
        click: () => { settings.outfit = o; saveSettings(); send('outfit', o); } })) },
    { type: 'separator' },
    { label: 'Always on top', type: 'checkbox', checked: settings.alwaysOnTop,
      click: (m) => { settings.alwaysOnTop = m.checked; saveSettings(); win.setAlwaysOnTop(m.checked, 'floating'); } },
    { label: 'Start when Windows starts', type: 'checkbox', checked: login,
      click: (m) => { app.setLoginItemSettings({ openAtLogin: m.checked, ...loginItem() }); refreshMenu(); } },
    { label: 'Open live page in browser', click: () => shell.openExternal(`http://127.0.0.1:${PORT}/`) },
    { type: 'separator' },
    { label: 'Show / hide', click: () => (win.isVisible() ? win.hide() : win.show()) },
    { label: 'Quit Milo', role: 'quit' },
  ]));
}

app.whenReady().then(async () => {
  loadSettings();
  // Run the bridge in this process; if another Milo (e.g. milo-term) already owns the port, just use that one.
  try {
    const srv = await import(pathToFileURL(path.join(__dirname, '..', 'server.mjs')).href);
    srv.setLogger(() => {});
    await srv.start(PORT);
  } catch (e) { console.error('bridge failed to start:', e.message); }

  createWindow();
  buildTray();

  // "the moment I open it": greet on unlock and on wake from sleep
  powerMonitor.on('unlock-screen', () => send('greet', greeting()));
  powerMonitor.on('resume', () => setTimeout(() => send('greet', greeting()), 1500));

  // Self-test: MILO_SELFTEST=out.png saves what the window shows after MILO_SELFTEST_MS, then quits.
  if (process.env.MILO_SELFTEST) {
    setTimeout(async () => {
      fs.writeFileSync(process.env.MILO_SELFTEST, (await win.webContents.capturePage()).toPNG());
      app.quit();
    }, Number(process.env.MILO_SELFTEST_MS || 3000));
  }
});

app.on('window-all-closed', () => app.quit());
