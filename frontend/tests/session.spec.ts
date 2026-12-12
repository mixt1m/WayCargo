import AxeBuilder from "@axe-core/playwright";
import { expect, test, type BrowserContext, type Page, type Route } from "@playwright/test";
import { homePath, safeReturnPath } from "../src/session/routes";

// The backend is replaced at the network boundary: these tests cover the browser side of the session contract.
const profile = {
  id: "019b0000-0000-7000-8000-000000000001", version: "1", email: "anna@waycargo.test", displayName: "Анна Тестова",
  phone: null as string | null, roles: ["Shipper", "Driver"], emailConfirmed: true, mfaEnabled: false,
};

function problem(route: Route, status: number, code: string, headers: Record<string, string> = {}) {
  return route.fulfill({ status, headers, contentType: "application/problem+json", body: JSON.stringify({ status, code }) });
}

async function backend(context: BrowserContext, { signedIn = true, roles = profile.roles } = {}) {
  const calls: string[] = [];
  const state = { active: 0, overlapped: false, issued: 0, revoked: 0 };
  const cookie = () => context.addCookies([{ name: "wc-csrf", value: "csrf-value", domain: "127.0.0.1", path: "/" }]);
  if (signedIn) await cookie();
  const session = () => ({
    accessToken: `token-${++state.issued}`, accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
    profile: { ...profile, roles },
  });
  await context.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.replace("/api/v1", "");
    calls.push(`${request.method()} ${path}`);
    if (path === "/auth/refresh") {
      state.overlapped ||= state.active++ > 0;
      await new Promise(resolve => setTimeout(resolve, 150));
      state.active--;
      return request.headers()["x-csrf-token"] === "csrf-value" ? route.fulfill({ json: session() }) : problem(route, 403, "Forbidden");
    }
    if (path === "/auth/login") {
      const { password, mfaCode } = request.postDataJSON() as { password: string; mfaCode: string | null };
      if (password !== "synthetic-pass-1") return problem(route, 401, "InvalidCredentials");
      if (roles.includes("Administrator") && !mfaCode) return problem(route, 401, "MfaRequired");
      await cookie();
      return route.fulfill({ json: session() });
    }
    if (path === "/users/me") {
      if (request.headers().authorization !== `Bearer token-${state.issued}` || state.issued <= state.revoked) return problem(route, 401, "Unauthorized");
      return route.fulfill({ json: { ...profile, roles }, headers: { ETag: '"1"' } });
    }
    return route.fulfill({ status: 204 });
  });
  return { calls, state };
}

const refreshes = (calls: string[]) => calls.filter(call => call === "POST /auth/refresh").length;

async function signIn(page: Page, password = "synthetic-pass-1") {
  await page.getByLabel("Почта").fill(profile.email);
  await page.getByLabel("Пароль").fill(password);
  await page.getByRole("button", { name: "Войти" }).click();
}

test("return address stays inside the application", () => {
  expect(safeReturnPath("/shipper/profile")).toBe("/shipper/profile");
  for (const value of ["//evil.test", "https://evil.test", "/\\evil.test", "/a\\b", "javascript:alert(1)", "", null]) {
    expect(safeReturnPath(value)).toBeUndefined();
  }
  expect(homePath(["Administrator"])).toBe("/admin/overview");
});

test("anonymous visitor signs in and returns to the requested page", async ({ page, context }) => {
  const { calls } = await backend(context, { signedIn: false });
  await page.goto("/shipper/profile");
  await expect(page).toHaveURL("/login?next=%2Fshipper%2Fprofile");
  expect(refreshes(calls)).toBe(0);
  await signIn(page, "wrong");
  await expect(page.getByText("Неверная почта, пароль")).toBeVisible();
  await signIn(page);
  await expect(page).toHaveURL("/shipper/profile");
  await expect(page.getByLabel("Имя")).toHaveValue(profile.displayName);
  const stored = await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }));
  expect(stored).not.toContain("token-");
});

test("administrator is asked for the authenticator code", async ({ page, context }) => {
  await backend(context, { signedIn: false, roles: ["Administrator"] });
  await page.goto("/login");
  await signIn(page);
  await page.getByLabel("Код подтверждения").fill("123456");
  await page.getByRole("button", { name: "Войти" }).click();
  await expect(page).toHaveURL("/admin/overview");
  await page.goto("/carrier/overview");
  await expect(page.getByText("Кабинет «Перевозчик» недоступен")).toBeVisible();
});

test("tabs never refresh at the same time", async ({ context }) => {
  const { calls, state } = await backend(context);
  const pages = await Promise.all([context.newPage(), context.newPage(), context.newPage()]);
  await Promise.all(pages.map(page => page.goto("/carrier/overview")));
  for (const page of pages) await expect(page.getByText("Здравствуйте, Анна Тестова!")).toBeVisible();
  expect(refreshes(calls)).toBe(3);
  expect(state.overlapped).toBe(false);
});

test("expired access token is renewed once and the request repeats", async ({ page, context }) => {
  const { calls, state } = await backend(context);
  await page.goto("/carrier/overview");
  await expect(page.getByText("Здравствуйте")).toBeVisible();
  state.revoked = state.issued;
  await page.getByRole("link", { name: "Профиль" }).click();
  await expect(page.getByLabel("Имя")).toHaveValue(profile.displayName);
  expect(refreshes(calls)).toBe(2);
});

test("server outage keeps the user signed in", async ({ page, context }) => {
  await backend(context);
  await page.route("**/api/v1/auth/refresh", route => route.abort());
  await page.goto("/carrier/overview");
  await expect(page.getByText("Сервер не отвечает")).toBeVisible();
  await page.unroute("**/api/v1/auth/refresh");
  await page.getByRole("button", { name: "Повторить" }).click();
  await expect(page.getByText("Здравствуйте")).toBeVisible();
});

test("sign-out ends the session in every tab", async ({ page, context }) => {
  await backend(context);
  const other = await context.newPage();
  for (const tab of [page, other]) {
    await tab.goto("/carrier/overview");
    await expect(tab.getByText("Здравствуйте")).toBeVisible();
  }
  await page.getByRole("button", { name: "Меню аккаунта" }).click();
  await page.getByRole("menuitem", { name: "Выйти" }).click();
  await expect(page).toHaveURL(/\/login/);
  await expect(other).toHaveURL(/\/login/);
});

test("profile conflict keeps the entered values", async ({ page, context }) => {
  await backend(context);
  let version = 1;
  await page.route("**/api/v1/users/me", async route => {
    if (route.request().method() !== "PATCH") return route.fulfill({ json: profile, headers: { ETag: `"${version}"` } });
    if (route.request().headers()["if-match"] !== `"${version}"`) return problem(route, 412, "PreconditionFailed");
    return route.fulfill({ json: { ...profile, ...route.request().postDataJSON() }, headers: { ETag: `"${++version}"` } });
  });
  await page.goto("/shipper/profile");
  await page.getByLabel("Имя").fill("Новое имя");
  version = 2;
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page.getByText("изменили в другом окне")).toBeVisible();
  await expect(page.getByLabel("Имя")).toHaveValue("Новое имя");
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page.getByText("Профиль сохранён")).toBeVisible();
  await expect(page.locator(".sidebar .profile")).toContainText("Новое имя");
});

test("registration reports mistakes and mail links hide their token", async ({ page, context }) => {
  const { calls } = await backend(context, { signedIn: false });
  await page.goto("/register");
  await page.getByRole("button", { name: "Зарегистрироваться" }).click();
  await expect(page.getByLabel("Пароль")).toHaveAttribute("aria-invalid", "true");
  await expect(page.getByText("Выберите хотя бы одну роль.")).toBeVisible();
  expect(calls).toEqual([]);

  await page.goto("/verify-email?userId=019b0000-0000-7000-8000-000000000001&token=secret%2Bvalue");
  await expect(page.getByRole("heading", { name: "Почта подтверждена" })).toBeVisible();
  await expect(page).toHaveURL("/verify-email");
  await page.goto("/reset-password?userId=019b0000-0000-7000-8000-000000000001&token=secret%2Bvalue");
  await expect(page.getByLabel("Пароль")).toBeVisible();
  await expect(page).toHaveURL("/reset-password");
});

for (const path of ["/login", "/register", "/shipper/profile", "/carrier/overview"]) {
  test(`${path} fits 1280 px and passes accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await backend(context, { signedIn: path.split("/").length > 2 });
    await page.goto(path);
    await expect(page.getByRole("heading").first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
    const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(results.violations).toEqual([]);
  });
}
