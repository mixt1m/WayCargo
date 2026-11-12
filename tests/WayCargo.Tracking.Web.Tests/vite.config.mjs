import { fileURLToPath } from "node:url";
import { defineConfig } from "vite";

export default defineConfig({
  oxc: { jsx: { runtime: "automatic" } },
  resolve: { dedupe: ["react", "react-dom", "react-leaflet", "leaflet", "@microsoft/signalr"] },
  server: { fs: { allow: [fileURLToPath(new URL("../../", import.meta.url))] } },
});
