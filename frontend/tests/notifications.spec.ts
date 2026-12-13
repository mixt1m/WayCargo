import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import { notificationHref, notificationTitle, type Notification } from "../src/features/notifications/notification-model";
import { backend, problem } from "./backend";
import { uuid } from "./trip-data";

const item = (id: string, type: string, change: Partial<Notification> = {}): Notification =>
  ({ id: uuid(id), resourceId: uuid("f0"), type, occurredAt: "2027-03-01T07:00:00Z", readAt: null, version: "1", outcome: null, ...change });
const read = { readAt: "2027-03-01T08:00:00Z", version: "2" };

test("events have a text and a page to open", () => {
  expect(notificationTitle(item("a1", "document.reviewed.v1", { outcome: "Rejected" }))).toBe("Документ отклонён");
  expect(notificationTitle(item("a2", "application.submitted.v2"))).toBe("Подан отклик на груз");
  expect(notificationTitle(item("a1", "something.new.v1"))).toBe("Новое событие");
  expect(["cargo.expired.v1", "application.submitted.v1", "order.loaded.v1", "document.reviewed.v1", "dispute.opened.v1"].map(type => notificationHref(item("a1", type), "carrier")))
    .toEqual([`/shipper/cargo/${uuid("f0")}`, "/carrier/applications", `/carrier/orders/${uuid("f0")}`, "/carrier/documents", `/carrier/disputes/${uuid("f0")}`]);
});

test("notifications are read one by one, together and by opening", async ({ page, context }) => {
  const items = [item("a1", "order.loaded.v1"), item("a2", "dispute.opened.v1"), item("a3", "application.rejected.v1"), item("a4", "document.reviewed.v1", { outcome: "Approved" }), item("a5", "cargo.published.v1", read)];
  const marked: string[] = [];
  await backend(context, {
    unread: "4",
    handle: (route, call) => {
      if (call === "GET /notifications") return route.fulfill({ json: { items, nextCursor: null, unreadCount: String(4 - marked.length) } });
      if (!call.endsWith("/read")) return problem(route, 404, "NotFound");
      marked.push(`${call.split("/")[2].slice(-2)} ${route.request().headers()["if-match"]}`);
      // The second one was already read in another tab.
      return marked.length === 2 ? problem(route, 412, "PreconditionFailed") : route.fulfill({ json: { ...items[0], ...read } });
    },
  });
  await page.goto("/carrier/notifications");
  const badge = page.locator(".nav-count");
  const unread = page.getByRole("listitem").filter({ hasText: "не прочитано" });
  await expect(badge).toHaveText("4 непрочитанных");
  await expect(unread).toHaveCount(4);
  await page.getByRole("button", { name: "Прочитано: По заказу открыт спор" }).click();
  await expect(unread).toHaveCount(3);
  await expect(badge).toHaveText("3 непрочитанных");
  await page.getByRole("link", { name: "Документ одобрен" }).click();
  await expect(page).toHaveURL("/carrier/documents");
  await expect.poll(() => marked).toEqual(['a2 "1"', 'a4 "1"']);

  await page.goBack();
  await page.getByRole("button", { name: "Прочитать все на странице" }).click();
  await expect(unread).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Прочитать все на странице" })).toHaveCount(0);
  expect(marked).toHaveLength(6);
});

test("a failure keeps the notification unread", async ({ page, context }) => {
  await backend(context, {
    unread: "1",
    handle: (route, call) => call === "GET /notifications"
      ? route.fulfill({ json: { items: [item("a1", "order.loaded.v1")], nextCursor: null, unreadCount: "1" } }) : problem(route, 503, "ProviderUnavailable"),
  });
  await page.goto("/shipper/notifications");
  await page.getByRole("button", { name: "Прочитано: Груз погружен" }).click();
  await expect(page.locator(".notice[role=alert]")).toBeVisible();
  await expect(page.getByText("не прочитано")).toHaveCount(1);
  await expect(page.locator(".nav-count")).toHaveText("1 непрочитанных");
});

test("the list fits 1280 px and passes accessibility checks", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await backend(context, {
    unread: "120",
    handle: route => route.fulfill({ json: { items: [item("a1", "order.loaded.v1"), item("a2", "review.moderated.v1"), item("a3", "cargo.expired.v1", read)], nextCursor: "next", unreadCount: "120" } }),
  });
  await page.goto("/shipper/notifications");
  await expect(page.locator(".nav-count")).toContainText("99+");
  await expect(page.getByRole("link", { name: "Срок публикации груза закончился" })).toHaveAttribute("href", `/shipper/cargo/${uuid("f0")}`);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
});
