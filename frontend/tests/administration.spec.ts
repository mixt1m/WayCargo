import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { AuditEntry, Review, User } from "../src/features/administration/administration-api";
import type { Order } from "../src/features/orders/order-model";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { uuid } from "./trip-data";

const checkPage = async (page: Page) => {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
};
test.beforeEach(({ page }) => page.setViewportSize({ width: 1280, height: 800 }));
const roles = ["Administrator"];
const longText = "Ругательства".repeat(20);

const user = (id: string, displayName: string, change: Partial<User["account"]> = {}): User => ({
  account: { id, version: "3", enabled: true, emailConfirmed: true, roles: ["Driver", "Shipper"], ...change },
  createdAt: "2027-02-01T07:00:00Z", displayName, email: `${id.slice(-2)}@waycargo.test`, phone: null, suspendedAt: null, suspensionReason: null,
});

test("an administrator blocks a user with a reason, never another administrator", async ({ page, context }) => {
  let target = user(uuid("d9"), "Борис Второй");
  const sent: { match: string; key: string; body: unknown }[] = [];
  await backend(context, { roles, handle: (route, call) => {
    if (call === "GET /admin/users") return route.fulfill({ json: { items: [target, user(profile.id, profile.displayName, { roles: ["Administrator"] }),
      user(uuid("d8"), "Вера Третья", { emailConfirmed: false })], nextCursor: null } });
    if (call !== `POST /admin/users/${target.account.id}/suspend`) return problem(route, 404, "NotFound");
    sent.push({ match: route.request().headers()["if-match"], key: route.request().headers()["idempotency-key"], body: route.request().postDataJSON() });
    if (sent.length === 1) return problem(route, 503, "ProviderUnavailable");
    target = { ...target, account: { ...target.account, enabled: false, version: "4" }, suspendedAt: "2027-03-02T07:00:00Z", suspensionReason: longText };
    return route.fulfill({ json: target.account });
  } });
  await page.goto("/admin/users");
  const row = page.getByRole("row", { name: /Борис Второй/ });
  await expect(row.getByText("Активен")).toBeVisible();
  await expect(page.getByText("Почта не подтверждена")).toBeVisible();
  await expect(page.getByRole("row", { name: /Анна Тестова/ }).getByRole("button")).toHaveCount(0);
  await row.getByRole("button", { name: "Заблокировать" }).click();
  const dialog = page.getByRole("dialog");
  const submit = dialog.getByRole("button", { name: "Заблокировать" });
  await submit.click();
  await expect(dialog.getByText("Напишите причину, до 500 символов.")).toBeVisible();
  await dialog.getByLabel("Причина").fill(longText);
  await submit.click();
  await expect(dialog.locator(".form > [role=alert]")).toBeVisible();
  await submit.click();
  await expect(page.getByText("Пользователь заблокирован: Борис Второй.")).toBeVisible();
  await expect(row.getByText("Заблокирован", { exact: true })).toBeVisible();
  await expect(row.getByRole("button")).toHaveCount(0);
  expect(sent[1]).toEqual({ match: '"3"', key: sent[0].key, body: { reason: longText } });
  await checkPage(page);
});

test("an administrator looks through the orders and opens one with its parties and disputes", async ({ page, context }) => {
  const id = uuid("f0");
  const order: Order = {
    applicationId: uuid("a1"), price: cargo.price, updatedAt: "2027-03-05T07:00:00Z", evidenceId: null, hasOpenDispute: true, reason: null,
    cargoTitle: cargo.title, contact: null, deliveredAt: null,
    order: { id, version: "4", cargoId, tripId: uuid("e1"), vehicleId: uuid("d1"), driverId: uuid("d9"), shipperId: uuid("d8"), state: "InTransit",
      confirmedAt: "2027-02-28T07:00:00Z", endedAt: null },
  };
  await backend(context, { roles,
    disputes: () => [{ id: uuid("b5"), orderId: id, driverId: uuid("d9"), shipperId: uuid("d8"), openedBy: uuid("d8"), openedAt: "2027-03-02T08:00:00Z",
      reason: "Помят ящик", evidenceIds: [], version: "1", resolvedBy: null, resolvedAt: null, resolution: null }],
    handle: (route, call) => {
      if (call === "GET /admin/orders") return route.fulfill({ json: new URL(route.request().url()).searchParams.get("cursor")
        ? { items: [{ ...order, cargoTitle: "Второй груз" }], nextCursor: null } : { items: [order], nextCursor: "next" } });
      if (call === `GET /admin/orders/${id}`) return route.fulfill({ json: { order,
        shipper: { displayName: "Вера Третья", phone: "+7 (900) 000-00-00" }, driver: { displayName: "Борис Второй", phone: null } } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: [{ state: "Confirmed", version: "1", actorId: null, reason: null, occurredAt: "2027-02-28T07:00:00Z" }], nextCursor: null } });
      return problem(route, 404, "NotFound");
    } });
  await page.goto("/admin/orders");
  await page.getByRole("button", { name: "Далее" }).click();
  await expect(page.getByRole("link", { name: "Второй груз" })).toBeVisible();
  await page.getByRole("button", { name: "Назад" }).click();
  await expect(page.getByText("открыт спор")).toBeVisible();
  await checkPage(page);
  await page.getByRole("link", { name: cargo.title }).click();
  await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
  await expect(page.getByRole("link", { name: "+7 (900) 000-00-00" })).toBeVisible();
  await expect(page.getByText("телефон не указан")).toBeVisible();
  await expect(page.getByRole("link", { name: "Помят ящик" })).toHaveAttribute("href", `/admin/disputes/${uuid("b5")}`);
  await checkPage(page);
});

test("an administrator hides a review and brings it back, a stale decision reloads the list", async ({ page, context }) => {
  let review: Review = { id: uuid("c1"), orderId: uuid("f0"), driverId: uuid("d9"), driverName: "Борис Второй", rating: 1, comment: longText,
    createdAt: "2027-03-02T07:00:00Z", version: "1", hidden: false, authorId: uuid("d9"), authorName: "Борис Второй",
    recipientId: profile.id, recipientName: profile.displayName, recipientRole: "Shipper" };
  const opposite: Review = { ...review, id: uuid("c2"), rating: 5, comment: null, hidden: true, recipientRole: "Driver",
    authorId: profile.id, authorName: profile.displayName, recipientId: review.driverId, recipientName: review.driverName };
  const sent: { match: string; body: { hidden: boolean; reason: string } }[] = [];
  await backend(context, { roles, handle: (route, call) => {
    if (call === "GET /admin/reviews") return route.fulfill({ json: { items: [review, opposite], nextCursor: null } });
    if (call !== `POST /admin/reviews/${review.id}/moderate`) return problem(route, 404, "NotFound");
    const body = route.request().postDataJSON() as { hidden: boolean; reason: string };
    sent.push({ match: route.request().headers()["if-match"], body });
    const stale = sent.length === 1;
    review = { ...review, hidden: !stale && body.hidden, version: String(sent.length + 1) };
    return stale ? problem(route, 412, "PreconditionFailed")
      : route.fulfill({ json: { id: review.id, orderId: review.orderId, version: review.version, hidden: review.hidden } });
  } });
  await page.goto("/admin/reviews");
  const decide = async (action: string) => {
    await page.getByRole("row").filter({ hasText: longText }).getByRole("button", { name: action }).click();
    const dialog = page.getByRole("dialog");
    await dialog.getByLabel("Причина").fill("Оскорбления");
    await dialog.getByRole("button", { name: action }).click();
  };
  await expect(page.getByRole("img", { name: "Оценка 1 из 5" })).toBeVisible();
  await expect(page.getByRole("cell", { name: /Анна Тестова.*Отправитель/ })).toBeVisible();
  await expect(page.getByRole("cell", { name: /Борис Второй.*Перевозчик/ })).toBeVisible();
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await decide("Скрыть");
  await expect(page.getByText("Отзыв уже изменён. Список обновлён.")).toBeVisible();
  await decide("Скрыть");
  await expect(page.getByText("Отзыв скрыт.")).toBeVisible();
  await expect(page.getByRole("row").filter({ hasText: longText }).getByText("Скрыт", { exact: true })).toBeVisible();
  await checkPage(page);
  await decide("Вернуть");
  await expect(page.getByText("Опубликован", { exact: true })).toBeVisible();
  expect(sent.map(({ match, body }) => [match, body.hidden])).toEqual([['"1"', true], ['"2"', true], ['"3"', false]]);
});

test("the audit explains every decision in words", async ({ page, context }) => {
  const entry = (number: number, operation: string, reason: string, userName: string | null = null): AuditEntry => ({ id: uuid(`1${number}`), actorId: profile.id,
    actorName: "Главный Администратор", userName, operation, resourceId: uuid(`2${number}`), reason, correlationId: uuid(`3${number}`), occurredAt: "2027-03-02T07:00:00Z" });
  await backend(context, { roles, handle: (route, call) => call === "GET /admin/audit" ? route.fulfill({ json: { nextCursor: null, items: [
    entry(1, "user.suspended", longText, "Борис Второй"), entry(2, "document.approved", "ApprovedAfterManualVerification"), entry(3, "document.rejected", "Не читается"),
    entry(4, "dispute.resolved.v1", "Скидка"), entry(5, "review.hidden", "Оскорбления"), entry(6, "review.restored", "Ошибка")] } }) : problem(route, 404, "NotFound") });
  await page.goto("/admin/audit");
  for (const text of ["Заблокирован пользователь", "Борис Второй", "Одобрен документ", "Проверен вручную", "Отклонён документ", "Решён спор", "Скрыт отзыв", "Возвращён отзыв"])
    await expect(page.getByText(text)).toBeVisible();
  await expect(page.getByRole("link", { name: "Открыть спор" })).toHaveAttribute("href", `/admin/disputes/${uuid("24")}`);
  await checkPage(page);
});
