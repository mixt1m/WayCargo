import { createRequire } from "node:module";
import { execFileSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

const { chromium, expect } = createRequire(new URL("../../frontend/package.json", import.meta.url))("@playwright/test");
const base = "http://localhost:55487";
const mail = "http://127.0.0.1:55488/api/v1/";
if (process.env.WAYCARGO_PUBLIC_URL !== base) throw Error("Source tests/R08/Environment.ps1 first");
const compose = (...args) => execFileSync("docker", ["compose", "--env-file", join(process.env.TEMP, "waycargo-r08", "synthetic.env"),
  "-p", "waycargo-r08", "-f", "compose.yaml", "-f", "docker/compose.test.yaml", "-f", "tests/R08/compose.yaml", ...args],
  { encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] }).trim();
const browser = await chromium.launch();
let stage = "register";
try {
  const account = { email: randomUUID() + "@example.invalid", password: randomUUID() + "Ax1!",
    displayName: "Synthetic account", roles: ["Shipper", "Driver"] };
  const response = await fetch(base + "/api/v1/auth/register", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(account)
  });
  if (response.status !== 202) throw Error("Registration failed");
  stage = "mail";
  let item;
  for (let attempt = 0; attempt < 20 && !item; attempt++) {
    await delay(500);
    const inbox = await (await fetch(mail + "messages")).json();
    item = inbox.messages.find(m => m.To.some(t => t.Address === account.email));
  }
  const message = await (await fetch(mail + "message/" + item.ID)).json();
  const link = message.Text.match(/http:\/\/localhost:55487\/verify-email\?\S+/)[0];
  stage = "recreate";
  const previous = compose("ps", "-q", "api");
  compose("up", "-d", "--no-deps", "--force-recreate", "--wait", "api");
  if (!previous || previous === compose("ps", "-q", "api")) throw Error("API was not replaced");
  stage = "confirmation";
  const page = await browser.newPage({ viewport: { width: 1366, height: 768 } });
  await page.route("**/*", route => new URL(route.request().url()).origin === base ? route.continue() : route.abort());
  await page.goto(link);
  await expect(page.getByRole("heading", { name: "Почта подтверждена" })).toBeVisible();
  stage = "login";
  await page.goto(base + "/login");
  await page.getByLabel("Почта").fill(account.email);
  await page.getByLabel("Пароль").fill(account.password);
  await page.getByRole("button", { name: "Войти" }).click();
  await page.waitForURL(/\/(carrier|shipper)\/overview$/, { timeout: 10000 });
  for (const role of ["shipper", "carrier"]) {
    stage = role;
    await page.goto(base + "/" + role + "/profile");
    await expect(page.getByLabel("Имя")).toHaveValue(account.displayName);
  }
  console.log("Confirmation after API replacement, login and both profiles passed");
} catch {
  // Avoid printing one-time URLs or credentials from the browser call log.
  throw Error("R08 session failed at " + stage);
} finally {
  await browser.close();
}
