// Loaded in <head> before anything paints, so a dark theme doesn't flash light first.
// The theme lives in a cookie because localStorage is per port and the desktop app gets a new port on every launch.
(() => {
  const saved = document.cookie.match(/(?:^|; )md-viewer-theme=(\w+)/)?.[1] || localStorage.getItem("md-viewer-theme");
  const system = matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
  document.documentElement.dataset.theme = ["light", "dark", "sepia", "slate"].includes(saved) ? saved : system;
})();
