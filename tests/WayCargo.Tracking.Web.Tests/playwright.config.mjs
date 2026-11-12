import { defineConfig } from "@playwright/test";

const url = "http://127.0.0.1:5187";
const channel = process.env.WAYCARGO_BROWSER_CHANNEL;

export default defineConfig({
  testMatch: "order-tracking.spec.mjs",
  use: { ...(channel ? { channel } : {}), baseURL: url },
  webServer: { command: "npm exec vite -- --host 127.0.0.1 --port 5187 --strictPort", url },
});
