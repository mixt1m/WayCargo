import { defineConfig } from "@playwright/test";

const baseURL = "http://127.0.0.1:3030";

export default defineConfig({
  testDir: "./tests",
  fullyParallel: true,
  workers: 2,
  // WAYCARGO_BROWSER_CHANNEL=msedge uses an installed browser instead of the downloaded Chromium.
  use: { baseURL, browserName: "chromium", channel: process.env.WAYCARGO_BROWSER_CHANNEL },
  webServer: {
    command: "npm run dev -- --hostname 127.0.0.1 --port 3030",
    url: `${baseURL}/health/live`,
    reuseExistingServer: !process.env.CI,
    env: { NEXT_TELEMETRY_DISABLED: "1" },
  },
});
