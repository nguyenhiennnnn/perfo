const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("perfoNav", {
  action: (name) => ipcRenderer.send("nav:action", name),
  onState: (callback) => {
    const listener = (_event, state) => callback(state);
    ipcRenderer.on("nav:state", listener);
    return () => ipcRenderer.removeListener("nav:state", listener);
  },
});
