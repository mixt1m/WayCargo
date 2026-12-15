import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { Order } from "../src/features/orders/order-model";
import type { OwnReview } from "../src/features/reviews/review-api";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { planned, uuid } from "./trip-data";

const id = uuid("f0");
const driverId = uuid("d9");
const closed: Order = {
  applicationId: uuid("a1"), price: cargo.price, updatedAt: "2027-03-05T07:00:00Z", evidenceId: null, hasOpenDispute: false, reason: null,
  cargoTitle: cargo.title, contact: { displayName: "Борис Второй", phone: null }, deliveredAt: "2027-03-02T07:00:00Z",
  order: { id, version: "5", cargoId, tripId: uuid("e1"), vehicleId: uuid("d1"), driverId, shipperId: profile.id, state: "Closed",
    confirmedAt: "2027-02-28T07:00:00Z", endedAt: "2027-03-05T07:00:00Z" },
};
const reviews = { items: [
  { id: uuid("c1"), rating: 5, comment: "Привёз вовремя", createdAt: "2027-03-01T07:00:00Z" },
  { id: uuid("c2"), rating: 4, comment: null, createdAt: "2027-02-01T07:00:00Z" }], nextCursor: null, count: "2", average: "4.5" };
const checkPage = async (page: Page) => {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
};

test("a shipper reviews the carrier of a finished order once", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  let review: OwnReview | undefined;
  const sent: { key: string; body: unknown }[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /orders/${id}`) return route.fulfill({ json: closed, headers: { ETag: '"5"' } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: [], nextCursor: null } });
      if (call === `GET /cargo/${cargoId}`) return route.fulfill({ json: cargo, headers: { ETag: '"1"' } });
      if (call === `GET /drivers/${driverId}/reviews`) return route.fulfill({ json: reviews });
      if (call === `GET /orders/${id}/review`) return review ? route.fulfill({ json: review }) : route.fulfill({ status: 204 });
      sent.push({ key: route.request().headers()["idempotency-key"], body: route.request().postDataJSON() });
      if (sent.length === 1) return problem(route, 503, "ProviderUnavailable");
      review = { rating: 4, comment: "Спасибо", createdAt: "2027-03-06T07:00:00Z", hidden: false };
      return route.fulfill({ status: 201, json: {} });
    },
  });
  await page.goto(`/shipper/orders/${id}`);
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByRole("heading", { name: "Оцените перевозчика" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await page.getByRole("button", { name: "Отправить отзыв" }).click();
  await expect(page.getByText("Поставьте оценку.")).toBeVisible();
  await checkPage(page);
  await page.getByRole("radio", { name: "4 Хорошо" }).check();
  await page.getByLabel("Комментарий, если хотите").fill("  Спасибо ");
  await page.getByRole("button", { name: "Отправить отзыв" }).click();
  await expect(page.locator(".review-form [role=alert]")).toBeVisible();
  await page.getByRole("button", { name: "Отправить отзыв" }).click();
  await expect(page.getByRole("heading", { name: "Ваш отзыв" })).toBeVisible();
  await expect(page.getByRole("img", { name: "Оценка 4 из 5" })).toBeVisible();
  expect(sent.map(item => item.body)).toEqual([{ rating: 4, comment: "Спасибо" }, { rating: 4, comment: "Спасибо" }]);
  expect(sent[0].key).toBe(sent[1].key);

  review = { ...review!, hidden: true };
  await page.reload();
  await expect(page.getByText("Администратор скрыл отзыв")).toBeVisible();
  await page.getByRole("button", { name: "отзывов: 2" }).click();
  await expect(page.getByRole("dialog").getByText("Привёз вовремя")).toBeVisible();
  await checkPage(page);
});

test("an order opened in the wrong workspace moves to the right one", async ({ page, context }) => {
  await backend(context, {
    handle: (route, call) => call === `GET /orders/${id}` ? route.fulfill({ json: closed, headers: { ETag: '"5"' } })
      : call.endsWith("/history") ? route.fulfill({ json: { items: [], nextCursor: null } })
      : call.startsWith("GET /cargo/") ? route.fulfill({ json: cargo, headers: { ETag: '"1"' } })
      : call.startsWith("GET /drivers/") ? route.fulfill({ json: { ...reviews, items: [], count: "0", average: null } }) : undefined,
  });
  await page.goto(`/carrier/orders/${id}`);
  await expect(page).toHaveURL(`/shipper/orders/${id}`);
  await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
});

for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
  test(`a carrier reviews the shipper of a closed order at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    const carrierOrder: Order = { ...closed, order: { ...closed.order, driverId: profile.id, shipperId: driverId, state: "Cancelled" } };
    let written: OwnReview | undefined;
    const { calls } = await backend(context, {
      handle: (route, call) => {
        if (call === `GET /orders/${id}`) return route.fulfill({ json: carrierOrder, headers: { ETag: '"5"' } });
        if (call === `GET /trips/${carrierOrder.order.tripId}`) return route.fulfill({ json: planned(), headers: { ETag: '"2"' } });
        if (call.endsWith("/history")) return route.fulfill({ json: { items: [], nextCursor: null } });
        if (call === `GET /orders/${id}/review`) return written ? route.fulfill({ json: written }) : route.fulfill({ status: 204 });
        if (call === `POST /orders/${id}/review`) {
          expect(route.request().postDataJSON()).toEqual({ rating: 5, comment: null });
          written = { rating: 5, comment: "Уже отправлен", createdAt: "2027-03-06T07:00:00Z", hidden: false };
          return problem(route, 409, "StateConflict");
        }
      },
    });
    await page.goto(`/carrier/orders/${id}`);
    await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
    await expect(page.getByRole("button", { name: "Отправить отзыв" })).toHaveCount(0);
    expect(calls).not.toContain(`GET /orders/${id}/review`);

    carrierOrder.order.state = "Closed";
    await page.reload();
    await expect(page.getByRole("heading", { name: "Оцените отправителя" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    await page.getByRole("radio", { name: "5 Отлично" }).check();
    await page.getByRole("button", { name: "Отправить отзыв" }).click();
    await expect(page.getByText("Уже отправлен")).toBeVisible();
    await expect(page.getByRole("button", { name: "Отправить отзыв" })).toHaveCount(0);
  });
}

test("a carrier sees the own reviews in the profile", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await backend(context, { handle: (route, call) => call === `GET /drivers/${profile.id}/reviews` ? route.fulfill({ json: reviews }) : undefined });
  await page.goto("/carrier/profile");
  await expect(page.getByText("Привёз вовремя")).toBeVisible();
  await expect(page.getByText("Средняя оценка 4,5, отзывов: 2")).toBeVisible();
  await checkPage(page);
  await page.goto("/shipper/profile");
  await expect(page.getByLabel("Имя")).toBeVisible();
  await expect(page.getByText("Отзывы обо мне")).toHaveCount(0);
});
