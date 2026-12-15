import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { Application } from "../src/features/applications/application-model";
import type { Order } from "../src/features/orders/order-model";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { id as tripId, planned, uuid, vehicle } from "./trip-data";

const list = (...items: unknown[]) => ({ json: { items, nextCursor: null, unreadCount: "0" } });
const checkPage = async (page: Page) => {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect(await page.evaluate(() => Array.from(document.querySelectorAll(".table-scroll")).some(node => node.scrollWidth > node.clientWidth))).toBe(false);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
};
const stat = (page: Page, name: string) => page.locator(".stat").filter({ has: page.getByRole("link", { name, exact: true }) }).locator("strong");
test.beforeEach(({ page }) => page.setViewportSize({ width: 1280, height: 800 }));

for (const [workspace, role] of [["carrier", "Driver"], ["shipper", "Shipper"], ["admin", "Administrator"]]) {
  test(`${role} sidebar fits all supported desktop sizes`, async ({ page, context }) => {
    await backend(context, { roles: [role], unread: "123" });
    await page.goto(`/${workspace}/overview`);
    const sidebar = page.locator(".sidebar");
    const menu = sidebar.locator(".sidebar-nav");
    await expect(menu.getByText("Обзор")).toBeVisible();
    for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
      await page.setViewportSize({ width, height });
      for (const container of [sidebar, menu]) {
        expect(await container.evaluate(node => node.scrollWidth - node.clientWidth), `${role} at ${width}×${height}`).toBe(0);
      }
    }
    // Reserve a classic scrollbar gutter even in Chromium builds with overlay scrollbars.
    await page.addStyleTag({ content: ".sidebar-nav { max-height: 160px; scrollbar-gutter: stable; } .sidebar-nav::-webkit-scrollbar { width: 24px; }" });
    const dimensions = await menu.evaluate(node => ({ horizontal: node.scrollWidth - node.clientWidth, vertical: node.scrollHeight - node.clientHeight }));
    expect(dimensions.vertical).toBeGreaterThan(0);
    expect(dimensions.horizontal).toBe(0);
    const links = menu.getByRole("link");
    await links.first().focus();
    for (let i = 1; i < await links.count(); i++) await page.keyboard.press("Tab");
    await expect(links.last()).toBeFocused();
    await expect(links.last()).toBeInViewport();
  });
}

const order = (tail: string, change: Partial<Order["order"]>): Order => ({
  applicationId: uuid("a1"), price: cargo.price, updatedAt: "2027-03-05T07:00:00Z", evidenceId: null, hasOpenDispute: false, reason: null,
  cargoTitle: `Груз ${tail}`, contact: null, deliveredAt: null,
  order: { id: uuid(tail), version: "4", cargoId, tripId, vehicleId: vehicle.id, driverId: uuid("d9"), shipperId: uuid("d8"), state: "InTransit",
    confirmedAt: new Date().toISOString(), endedAt: null, ...change },
});
const application = (tail: string, state: Application["state"]): Application => ({ id: uuid(tail), version: "1", state, cargoId, tripId, driverId: profile.id,
  shipperId: uuid("d8"), price: cargo.price, pickup: cargo.pickup.window, delivery: cargo.delivery.window, expiresAt: "2027-03-01T09:00:00Z", orderId: null, reason: null });
const event = { id: uuid("c1"), version: "1", userId: profile.id, type: "order.loaded.v1", resourceId: uuid("f1"), occurredAt: "2027-03-01T09:00:00Z", readAt: null, outcome: null };

test("a carrier sees trips, load, orders and what is missing for admission", async ({ page, context }) => {
  const trip = { ...planned(), state: "Active" as const };
  await backend(context, { handle: (route, call) => {
    switch (call) {
      case "GET /trips/mine": return route.fulfill(list(...(["Planned", "Active", "Completed"] as const).map((state, index) => ({ id: index === 1 ? tripId : uuid(`7${index}`),
        version: "1", vehicleId: vehicle.id, state, origin: "Москва, Складская улица, 1", destination: "Самара, Заводское шоссе, 5", departure: "2027-03-01T06:00:00Z", latestEnd: "2027-03-02T16:00:00Z" }))));
      case `GET /trips/${tripId}`: return route.fulfill({ json: trip, headers: { ETag: '"2"' } });
      case "GET /vehicles/mine": return route.fulfill(list(vehicle, { ...vehicle, id: uuid("d2"), active: false }));
      case "GET /orders/mine": return route.fulfill(list(order("f1", { driverId: profile.id }), order("f2", { driverId: profile.id, state: "Closed" }), order("f3", { shipperId: profile.id })));
      case "GET /transport-applications/mine": return route.fulfill(list(application("a1", "Pending"), application("a2", "Rejected")));
      case "GET /documents/mine": return route.fulfill(list({ id: uuid("e1"), version: "2", purpose: "DriverLicense", subjectId: profile.id, state: "Rejected", format: "Pdf", sizeBytes: 100,
        createdAt: "2027-02-01T07:00:00Z", current: true, rejectionReason: "Не читается" }));
      case "GET /notifications": return route.fulfill(list(event));
      default: return problem(route, 404, "NotFound");
    }
  } });
  await page.goto("/carrier/overview");
  for (const [name, value] of [["Рейсы", "2"], ["Автомобили", "1"], ["Заказы в работе", "1"], ["Отклики без ответа", "1"]]) await expect(stat(page, name)).toHaveText(value);
  await expect(page.getByText("Водительское удостоверение: файл отклонён")).toBeVisible();
  await expect(page.getByText("Нет документов на машины: 1")).toBeVisible();
  await expect(page.getByText("Укажите телефон")).toBeVisible();
  await expect(page.getByRole("progressbar")).toHaveCount(1);
  await expect(page.getByText("Загрузка неизвестна")).toBeVisible();
  await expect(page.getByRole("row", { name: /Самара/ }).first()).toContainText("В пути");
  await expect(page.getByRole("link", { name: "Груз f1" })).toHaveAttribute("href", `/carrier/orders/${uuid("f1")}`);
  await expect(page.getByRole("link", { name: "Груз погружен" })).toBeVisible();
  await checkPage(page);
});

test("a shipper sees applications to decide on, and one failure leaves the rest", async ({ page, context }) => {
  let broken = true;
  await backend(context, { handle: (route, call) => {
    switch (call) {
      case "GET /cargo/mine": return broken ? problem(route, 503, "ProviderUnavailable") : route.fulfill(list({ ...cargo, state: "Published" }, { ...cargo, id: uuid("92"), title: "Без откликов", state: "Published" }));
      case `GET /cargo/${cargoId}/transport-applications`: return route.fulfill(list(application("a1", "Pending"), application("a2", "Pending"), application("a3", "Withdrawn")));
      case "GET /orders/mine": return route.fulfill(list(order("f1", { shipperId: profile.id, state: "Delivered" }), order("f2", { shipperId: profile.id })));
      default: return call.startsWith("GET") ? route.fulfill(list()) : problem(route, 404, "NotFound");
    }
  } });
  await page.goto("/shipper/overview");
  await expect(stat(page, "Заказы в работе")).toHaveText("2");
  await expect(stat(page, "Ждут приёмки")).toHaveText("1");
  await expect(stat(page, "Отклики без ответа")).toHaveText("—");
  broken = false;
  await page.getByRole("button", { name: "Повторить" }).click();
  await expect(stat(page, "Грузы в поиске")).toHaveText("2");
  await expect(stat(page, "Отклики без ответа")).toHaveText("2");
  await expect(page.getByRole("table", { name: "Грузы в поиске" }).getByRole("row").nth(1)).toContainText(cargo.title);
  await expect(page.getByText("Проверьте и примите груз: Груз f1")).toBeVisible();
  await expect(page.getByText("Событий пока нет.")).toBeVisible();
  await checkPage(page);
});

test("an administrator sees the queues and counts of the week", async ({ page, context }) => {
  const account = (tail: string, createdAt: string) => ({ account: { id: uuid(tail), version: "1", enabled: true, emailConfirmed: true, roles: ["Driver"] }, createdAt,
    displayName: "Борис Второй", email: "b@waycargo.test", phone: null, suspendedAt: null, suspensionReason: null });
  await backend(context, { roles: ["Administrator"], handle: (route, call) => {
    switch (call) {
      case "GET /admin/documents": return route.fulfill({ json: { nextCursor: "next", items: [{ id: uuid("e1"), version: "1", purpose: "DriverLicense", ownerId: uuid("d9"), ownerName: "Борис Второй",
        vehicle: null, format: "Pdf", sizeBytes: 100, createdAt: "2027-02-01T07:00:00Z" }] } });
      case "GET /admin/disputes": return route.fulfill(list({ id: uuid("b5"), orderId: uuid("f1"), driverId: uuid("d9"), shipperId: uuid("d8"), openedBy: uuid("d8"), openedAt: "2027-03-02T08:00:00Z",
        reason: "Помят ящик", evidenceIds: [], version: "1", resolvedBy: null, resolvedAt: null, resolution: null }));
      case "GET /admin/orders": return route.fulfill(list(order("f1", {}), order("f2", { confirmedAt: "2020-01-01T00:00:00Z" })));
      case "GET /admin/users": return route.fulfill(list(account("d1", new Date().toISOString()), account("d2", "2020-01-01T00:00:00Z")));
      case "GET /admin/audit": return route.fulfill(list({ id: uuid("11"), actorId: profile.id, actorName: "Анна", userName: "Борис Второй", operation: "user.suspended", resourceId: uuid("d9"),
        reason: "Обман", correlationId: uuid("31"), occurredAt: "2027-03-02T07:00:00Z" }));
      default: return problem(route, 404, "NotFound");
    }
  } });
  await page.goto("/admin/overview");
  for (const [name, value] of [["Документы на проверке", "1+"], ["Нерешённые споры", "1"], ["Новые заказы", "1"], ["Новые пользователи", "1"]]) await expect(stat(page, name)).toHaveText(value);
  await expect(page.getByRole("link", { name: "Помят ящик" })).toHaveAttribute("href", `/admin/disputes/${uuid("b5")}`);
  await expect(page.getByRole("link", { name: "Груз f1" })).toHaveAttribute("href", `/admin/orders/${uuid("f1")}`);
  await expect(page.getByText("Заблокирован пользователь: Борис Второй")).toBeVisible();
  await checkPage(page);
});
