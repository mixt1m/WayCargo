import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { newestFirst, reasonText, type Application } from "../src/features/applications/application-model";
import { backend, problem } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { id as tripId, uuid } from "./trip-data";

const window = { start: "2027-03-01T10:00:00Z", end: "2027-03-01T15:00:00Z" };
const item = (suffix: string, change: Partial<Application> = {}): Application => ({
  id: uuid(suffix), version: "1", state: "Pending", cargoId, tripId, driverId: uuid("d1"), shipperId: uuid("01"), orderId: null, reason: null,
  price: { amount: "48000.00", currency: "RUB" }, pickup: window, delivery: window, expiresAt: "2027-02-28T12:00:00Z", ...change,
});
const rating = { items: [], nextCursor: null, count: "12", average: "4.50" };
const fresh = { items: [], nextCursor: null, count: "0", average: null };
const etag = { ETag: '"2"' };

test("reasons are explained without codes", () => {
  expect(reasonText(item("1", { state: "Rejected", reason: "Нужен рефрижератор" }))).toBe("Нужен рефрижератор");
  expect(reasonText(item("1", { state: "Invalidated", reason: "AnotherApplicationApproved" }))).toBe("Отправитель выбрал другого перевозчика.");
  expect(reasonText(item("1", { state: "Invalidated", reason: "SomethingNew" }))).toBe("Условия изменились.");
  expect(reasonText(item("1", { state: "Expired", reason: "Expired" }))).toBeUndefined();
  expect(newestFirst([item("a1"), item("a3"), item("a2")]).map(entry => entry.id)).toEqual([uuid("a3"), uuid("a2"), uuid("a1")]);
});

test("a carrier reads every page and withdraws a primary application without a trip", async ({ page, context }) => {
  let pending = item("a3", { tripId: null });
  const sent: string[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /transport-applications/mine") {
        return route.fulfill({ json: new URL(route.request().url()).searchParams.has("cursor") ? { items: [pending], nextCursor: null }
          : { items: [item("a1", { state: "Rejected", reason: "Нужен рефрижератор", cargoId: uuid("c9") })], nextCursor: "next" } });
      }
      if (call === `GET /cargo/${cargoId}`) return route.fulfill({ json: cargo, headers: etag });
      if (call === `POST /transport-applications/${pending.id}/withdraw`) {
        sent.push(`${route.request().headers()["if-match"]} ${route.request().headers()["idempotency-key"]}`);
        if (sent.length === 1) return problem(route, 503, "ProviderUnavailable");
        pending = { ...pending, state: "Withdrawn", version: "2" };
        return route.fulfill({ json: pending, headers: etag });
      }
      return problem(route, 404, "NotFound");
    },
  });
  await page.goto("/carrier/applications");
  const rows = page.getByRole("row");
  await expect(rows.nth(1)).toContainText("Оборудование в ящиках");
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(rows.nth(1).getByText("Основной груз")).toBeVisible();
    await expect(rows.nth(1).getByRole("link", { name: "Открыть рейс" })).toHaveCount(0);
  }
  await expect(page.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
  await expect(rows.nth(2)).toContainText("Груз больше не опубликован");
  await expect(rows.nth(2)).toContainText("Нужен рефрижератор");
  await page.getByRole("button", { name: "Отозвать" }).click();
  const confirm = page.getByRole("dialog").getByRole("button", { name: "Отозвать", exact: true });
  await confirm.click();
  await expect(page.getByRole("dialog").getByRole("alert")).toBeVisible();
  await confirm.click();
  await expect(rows.nth(1)).toContainText("Отозван");
  expect(sent[0]).toMatch(/^"1" /);
  expect(sent[0]).toBe(sent[1]);
  await page.getByRole("tab", { name: "Ждут ответа" }).click();
  await expect(page.getByText("Нет откликов без ответа")).toBeVisible();
});

test("a shipper rejects one application and approves another", async ({ page, context }) => {
  let items = [item("a1", { tripId: null }), item("a2", { driverId: uuid("d2") })];
  let published = true;
  let approvals = 0;
  const reasons: unknown[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /cargo/mine") {
        expect(new URL(route.request().url()).searchParams.get("state")).toBe("Published");
        return route.fulfill({ json: { items: published ? [cargo] : [], nextCursor: null } });
      }
      if (call === `GET /cargo/${cargoId}/transport-applications`) return route.fulfill({ json: { items, nextCursor: null } });
      if (call === `GET /drivers/${uuid("d1")}/reviews`) return route.fulfill({ json: rating });
      if (call === `GET /drivers/${uuid("d2")}/reviews`) return route.fulfill({ json: fresh });
      if (call === `POST /transport-applications/${uuid("a2")}/reject`) {
        reasons.push(route.request().postDataJSON());
        items = [items[0], { ...items[1], state: "Rejected", version: "2" }];
        return route.fulfill({ json: items[1], headers: etag });
      }
      if (call === `POST /transport-applications/${uuid("a1")}/approve`) {
        if (++approvals === 1) return problem(route, 503, "ProviderUnavailable");
        if (approvals === 2) return problem(route, 409, "StaleVersion");
        published = false;
        return route.fulfill({ status: 201, json: { id: uuid("f0") }, headers: etag });
      }
      return problem(route, 404, "NotFound");
    },
  });
  await page.goto("/shipper/applications");
  const known = page.getByRole("row").filter({ hasText: "отзывов: 12" });
  const unknown = page.getByRole("row").filter({ hasText: "Новый перевозчик" });
  await expect(known).toContainText("4,5");
  await expect(page.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
  await unknown.getByRole("button", { name: "Отклонить" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Отклонить" }).click();
  await expect(dialog.getByText("Напишите причину")).toBeVisible();
  await dialog.getByLabel("Причина").fill("  Нужен рефрижератор ");
  await dialog.getByRole("button", { name: "Отклонить" }).click();
  await expect(unknown).toHaveCount(0);
  expect(reasons).toEqual([{ reason: "Нужен рефрижератор" }]);

  await known.getByRole("button", { name: "Принять" }).click();
  await dialog.getByRole("button", { name: "Выбрать" }).click();
  await expect(dialog.getByText("Отклик остаётся в силе")).toBeVisible();
  await dialog.getByRole("button", { name: "Выбрать" }).click();
  await expect(page.getByText("изменились во время проверки")).toBeVisible();
  await expect(dialog).toHaveCount(0);
  await known.getByRole("button", { name: "Принять" }).click();
  await dialog.getByRole("button", { name: "Выбрать" }).click();
  await expect(page.getByText("заказ создан")).toBeVisible();
  await expect(page.getByRole("link", { name: "Открыть заказ" })).toHaveAttribute("href", `/shipper/orders/${uuid("f0")}`);
  await expect(page.getByText("Нет опубликованных грузов")).toBeVisible();
});

async function checkPage(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(results.violations).toEqual([]);
}
for (const path of ["/carrier/applications", "/shipper/applications", `/shipper/cargo/${cargoId}`]) {
  test(`applications on ${path} fit 1280 px and pass accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const list = { items: [item("a1", { state: "Invalidated", reason: "TermsChanged" }), item("a2", { state: "Approved" }), item("a3")], nextCursor: null };
    await backend(context, {
      handle: (route, call) => route.fulfill({
        headers: etag, json: call === "GET /cargo/mine" ? { items: [cargo], nextCursor: null } : call.endsWith("/reviews") ? rating
          : call === `GET /cargo/${cargoId}` ? cargo : list,
      }),
    });
    await page.goto(path);
    await expect(page.getByText("Ждёт ответа").first()).toBeVisible();
    await expect(page.getByText(path.startsWith("/carrier") ? "Ногинск" : "4,5").first()).toBeVisible();
    await checkPage(page);
  });
}
