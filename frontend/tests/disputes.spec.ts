import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { Dispute } from "../src/features/disputes/dispute-api";
import type { HistoryEntry, Order } from "../src/features/orders/order-model";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { uuid } from "./trip-data";

const id = uuid("f0");
const driverId = uuid("d9");
const order = (version: number, change: Partial<Order> = {}): Order => ({
  applicationId: uuid("a1"), price: cargo.price, updatedAt: "2027-03-05T07:00:00Z", evidenceId: uuid("e9"), hasOpenDispute: false, reason: null,
  cargoTitle: cargo.title, contact: { displayName: "Борис Второй", phone: null }, deliveredAt: "2027-03-02T07:00:00Z",
  order: { id, version: String(version), cargoId, tripId: uuid("e1"), vehicleId: uuid("d1"), driverId, shipperId: profile.id, state: "Delivered",
    confirmedAt: "2027-02-28T07:00:00Z", endedAt: null }, ...change,
});
const dispute = (change: Partial<Dispute> = {}): Dispute => ({
  id: uuid("b5"), orderId: id, driverId, shipperId: profile.id, openedBy: profile.id, openedAt: "2027-03-02T08:00:00Z", reason: "Помят ящик",
  evidenceIds: [uuid("e1"), uuid("e2")], version: "1", resolvedBy: null, resolvedAt: null, resolution: null, ...change,
});
const solved = { version: "2", resolvedAt: "2027-03-03T08:00:00Z", resolvedBy: uuid("aa"), resolution: "Стороны договорились о скидке." };
const history: HistoryEntry[] = [{ state: "Confirmed", version: "1", actorId: null, reason: null, occurredAt: "2027-02-28T07:00:00Z" }];
const photo = (name: string) => ({ name, mimeType: "image/png", buffer: Buffer.from("png") });
const checkPage = async (page: Page) => {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
};

test("a shipper opens a dispute with files, which are stored once", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  let version = 5;
  let disputes: Dispute[] = [];
  let uploads = 0;
  const sent: { match: string; body: unknown }[] = [];
  await backend(context, {
    disputes: () => disputes,
    handle: (route, call) => {
      if (call === `GET /orders/${id}`) return route.fulfill({ json: order(version, { hasOpenDispute: disputes.length > 0 }), headers: { ETag: `"${version}"` } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: history, nextCursor: null } });
      if (call === `GET /cargo/${cargoId}`) return route.fulfill({ json: cargo, headers: { ETag: '"1"' } });
      if (call === `GET /drivers/${driverId}/reviews`) return route.fulfill({ json: { items: [], nextCursor: null, count: "0", average: null } });
      if (call === "POST /documents") return route.fulfill({ status: 201, json: { id: uuid(`e${++uploads}`) } });
      if (call !== `POST /orders/${id}/disputes`) return problem(route, 404, "NotFound");
      sent.push({ match: route.request().headers()["if-match"], body: route.request().postDataJSON() });
      version++;
      if (sent.length === 1) return problem(route, 412, "PreconditionFailed");
      disputes = [dispute()];
      return route.fulfill({ status: 201, json: disputes[0] });
    },
  });
  await page.goto(`/shipper/orders/${id}`);
  await page.getByRole("button", { name: "Открыть спор" }).click();
  const dialog = page.getByRole("dialog");
  const submit = dialog.getByRole("button", { name: "Открыть спор" });
  await dialog.getByLabel("Файлы, если есть").setInputFiles([photo("a.png"), { ...photo("b.txt"), mimeType: "text/plain" }]);
  await submit.click();
  await expect(dialog.getByText("Опишите, что случилось")).toBeVisible();
  await expect(dialog.getByText("b.txt: Подходят только")).toBeVisible();
  await dialog.getByLabel("Файлы, если есть").setInputFiles([photo("a.png"), photo("b.png")]);
  await dialog.getByLabel("Что случилось").fill(" Помят ящик ");
  await submit.click();
  await expect(dialog.getByText("Заказ изменился")).toBeVisible();
  await submit.click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByText("Вы открыли спор")).toBeVisible();
  await expect(page.getByText("Ждёт решения")).toBeVisible();
  await expect(page.getByRole("button", { name: "Файл 2" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Открыть спор" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Принять груз" })).toHaveCount(0);
  expect(uploads).toBe(2);
  const body = { reason: "Помят ящик", evidenceIds: [uuid("e1"), uuid("e2")] };
  expect(sent).toEqual([{ match: '"5"', body }, { match: '"6"', body }]);
  await checkPage(page);
});

test("a notification of a dispute opens its order with the decision", async ({ page, context }) => {
  await backend(context, {
    disputes: () => [dispute({ ...solved, openedBy: driverId })],
    handle: (route, call) => call === `GET /disputes/${uuid("b5")}` ? route.fulfill({ json: dispute(solved), headers: { ETag: '"2"' } })
      : call === `GET /orders/${id}` ? route.fulfill({ json: order(7), headers: { ETag: '"7"' } })
      : call.endsWith("/history") ? route.fulfill({ json: { items: history, nextCursor: null } })
      : call.startsWith("GET /cargo/") ? route.fulfill({ json: cargo, headers: { ETag: '"1"' } }) : problem(route, 404, "NotFound"),
  });
  await page.goto(`/shipper/disputes/${uuid("b5")}`);
  await expect(page).toHaveURL(`/shipper/orders/${id}`);
  await expect(page.getByText("Спор открыл перевозчик")).toBeVisible();
  await expect(page.getByText(solved.resolution)).toBeVisible();
  await expect(page.getByRole("button", { name: "Открыть спор" })).toBeVisible();
});

test("an administrator finds an open dispute and resolves it", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  let item = dispute();
  const asked: (string | null)[] = [];
  const sent: { match: string; key: string; body: unknown }[] = [];
  await backend(context, {
    roles: ["Administrator"],
    handle: (route, call) => {
      if (call === "GET /admin/disputes") {
        const open = new URL(route.request().url()).searchParams.get("open");
        asked.push(open);
        return route.fulfill({ json: { items: open === "true" && item.resolvedAt ? [] : [item], nextCursor: null } });
      }
      if (call === `GET /admin/disputes/${item.id}`) return route.fulfill({ json: { dispute: item,
        shipper: { displayName: "Анна Тестова", phone: "+7 (900) 000-00-00" }, driver: { displayName: "Борис Второй", phone: null } }, headers: { ETag: `"${item.version}"` } });
      if (call === `GET /orders/${id}`) return route.fulfill({ json: order(6, { hasOpenDispute: !item.resolvedAt, contact: null }), headers: { ETag: '"6"' } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: history, nextCursor: null } });
      sent.push({ match: route.request().headers()["if-match"], key: route.request().headers()["idempotency-key"], body: route.request().postDataJSON() });
      if (sent.length === 1) return problem(route, 503, "ProviderUnavailable");
      item = dispute(solved);
      return route.fulfill({ json: item });
    },
  });
  await page.goto("/admin/disputes");
  await expect(page.getByRole("link", { name: "Помят ящик" })).toBeVisible();
  await checkPage(page);
  await page.getByRole("link", { name: "Помят ящик" }).click();
  await expect(page.getByRole("heading", { name: `Спор: ${cargo.title}` })).toBeVisible();
  await expect(page.getByRole("link", { name: "+7 (900) 000-00-00" })).toBeVisible();
  await expect(page.getByText("телефон не указан")).toBeVisible();
  await checkPage(page);
  const submit = page.getByRole("button", { name: "Решить спор" });
  await submit.click();
  await expect(page.getByText("Напишите решение, до 1000 символов.")).toBeVisible();
  await page.getByLabel("Что решили").fill(solved.resolution);
  await submit.click();
  await expect(page.locator(".form [role=alert]")).toBeVisible();
  await submit.click();
  await expect(page.getByText("Решение администратора")).toBeVisible();
  await expect(submit).toHaveCount(0);
  expect(sent[1]).toEqual({ match: '"1"', key: sent[0].key, body: { resolution: solved.resolution } });
  await page.getByRole("link", { name: "Споры" }).first().click();
  await expect(page.getByText("Нерешённых споров нет")).toBeVisible();
  await page.getByRole("tab", { name: "Все" }).click();
  await expect(page.getByText("Решён", { exact: true })).toBeVisible();
  expect(new Set(asked)).toEqual(new Set(["true", "false"]));
});
