// The only bridge between the page and the desktop: move the window, receive tray commands.
// No Node APIs are exposed to the page.
const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('miloDesktop', {
  moveBy: (dx, dy) => ipcRenderer.send('milo:moveBy', Number(dx), Number(dy)),
  onCommand: (fn) => ipcRenderer.on('milo:cmd', (_e, cmd, arg) => fn(String(cmd), arg == null ? undefined : String(arg))),
});
