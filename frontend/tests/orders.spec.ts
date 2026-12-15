import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { orderSteps, orderStop, type HistoryEntry, type Order } from "../src/features/orders/order-model";
import type { Trip } from "../src/features/trips/trip-model";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { id as tripId, planned, uuid } from "./trip-data";

const id = uuid("f0");
const price = cargo.price;
type State = Order["order"]["state"];
const email = "other@waycargo.test";
const order = (state: State, version = 1, change: Partial<Order> = {}): Order => ({
  applicationId: uuid("a1"), price, updatedAt: "2027-03-01T07:00:00Z", evidenceId: null, hasOpenDispute: false, reason: null,
  cargoTitle: cargo.title, contact: { displayName: "Борис Второй",
    phone: state === "Closed" || state === "Cancelled" ? null : "+7 (900) 000-00-00",
    email: state === "Closed" || state === "Cancelled" ? null : email },
  deliveredAt: state === "Delivered" ? "2027-03-02T07:00:00Z" : null,
  order: { id, version: String(version), cargoId, tripId, vehicleId: uuid("d1"), driverId: profile.id, shipperId: uuid("02"), state,
    confirmedAt: "2027-02-28T07:00:00Z", endedAt: null }, ...change,
});
const asShipper = (item: Order): Order => ({ ...item, order: { ...item.order, driverId: uuid("d9"), shipperId: profile.id } });
const states: State[] = ["Confirmed", "Loaded", "InTransit", "Delivered", "Closed"];
const history = (state: State): HistoryEntry[] => states.slice(0, states.indexOf(state) + 1).map((item, index) =>
  ({ state: item, version: String(index + 1), actorId: null, reason: null, occurredAt: `2027-03-0${index + 1}T07:00:00Z` }));
const rating = { items: [], nextCursor: null, count: "0", average: null };

// The plan of a trip with the order: start, pickup, delivery, end.
function trip(completed: number, state: Trip["state"] = "Active"): Trip {
  const base = planned();
  const [start, , end] = base.plan!.stops;
  const visit = ({ place, window, serviceSeconds }: typeof cargo.pickup) => ({ place, window, serviceSeconds });
  const added = (kind: "Pickup" | "Delivery") => ({ ...end, stop: { ...end.stop, id: uuid(kind === "Pickup" ? "b1" : "b2"), kind, orderId: id, cargoId,
    visit: visit(kind === "Pickup" ? cargo.pickup : cargo.delivery) } });
  const stops = [start, added("Pickup"), added("Delivery"), end].map((item, index) =>
    ({ ...item, stop: { ...item.stop, state: index < completed ? "Completed" as const : "Pending" as const } }));
  return { ...base, state, plan: { ...base.plan!, stops }, commitments: [{ orderId: id, cargo: {
    id: cargoId, version: "3", shipperId: uuid("02"), state: "Assigned", offerPrice: price, pieces: [], expiresAt: "2027-03-01T10:00:00Z",
    pickup: visit(cargo.pickup), delivery: visit(cargo.delivery), totalMassKg: "800.000", totalVolumeM3: "3.200" } }] };
}

test("steps show the past and the stages ahead", () => {
  expect(orderSteps(history("Loaded")).map(({ label, at }) => [label, !!at])).toEqual([
    ["Перевозчик выбран", true], ["Груз погружен", true], ["Груз в пути", false], ["Груз доставлен", false], ["Отправитель принял груз", false]]);
  const entry = history("Confirmed")[0];
  expect(orderSteps([entry, { ...entry, state: "Cancelled", reason: "Сломалась машина" }]).at(-1)).toEqual(
    { label: "Заказ отменён", at: entry.occurredAt, note: "Сломалась машина" });
  expect(orderSteps([entry, { ...entry, reason: "DisputeOpened" }])[1].label).toBe("Открыт спор");
  expect(orderStop(trip(1), id, "Pickup")).toEqual({ id: uuid("b1"), reachable: true });
  expect(orderStop(trip(0), id, "Pickup")?.reachable).toBe(false);
  expect(orderStop(trip(1, "Planned"), id, "Pickup")?.reachable).toBe(false);
});

test("a carrier loads, drives and hands over the cargo", async ({ page, context }) => {
  let state: State = "Confirmed";
  let completed = 0;
  let uploads = 0;
  const sent: [string, unknown, string][] = [];
  await backend(context, {
    handle: (route, call) => {
      const version = states.indexOf(state) + 1;
      if (call === `GET /orders/${id}`) return route.fulfill({ json: order(state, version, { evidenceId: state === "Delivered" ? uuid("e9") : null }), headers: { ETag: `"${version}"` } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: history(state), nextCursor: null } });
      if (call === `GET /trips/${tripId}`) return route.fulfill({ json: trip(completed), headers: { ETag: '"1"' } });
      if (call === "POST /documents") {
        uploads++;
        const body = route.request().postDataBuffer()!.toString("latin1");
        expect(body).toContain("DeliveryEvidence");
        expect(body).toContain(id);
        expect(route.request().headers()["content-type"]).toContain("multipart/form-data; boundary=");
        return uploads === 1 ? problem(route, 415, "UnsupportedMediaType") : route.fulfill({ status: 201, json: { id: uuid("e9") } });
      }
      if (call === `GET /documents/${uuid("e9")}/download-url`) return route.fulfill({ json: { url: "https://files.test/act", expiresAt: "2027-03-02T08:00:00Z" } });
      if (call.startsWith(`POST /orders/${id}/`)) {
        const action = call.split("/").at(-1)!;
        const before = sent.length;
        sent.push([action, route.request().postDataJSON(), route.request().headers()["if-match"]]);
        if (action === "delivered" && sent[before - 1][0] !== "delivered") return problem(route, 503, "ProviderUnavailable");
        state = action === "loaded" ? "Loaded" : action === "in-transit" ? "InTransit" : "Delivered";
        if (action !== "in-transit") completed++;
        return route.fulfill({ json: order(state).order, headers: { ETag: '"9"' } });
      }
      return problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/carrier/orders/${id}`);
  await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
  await expect(page.getByText("Борис Второй")).toBeVisible();
  await expect(page.getByRole("link", { name: "+7 (900) 000-00-00" })).toHaveAttribute("href", "tel:+79000000000");
  await expect(page.getByRole("link", { name: email })).toHaveAttribute("href", `mailto:${email}`);
  await expect(page.getByText("когда пройдены все остановки рейса перед ней")).toBeVisible();
  completed = 1;
  await page.reload();
  await page.getByRole("button", { name: "Груз погружен" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Погружен" }).click();
  await page.getByRole("button", { name: "Выехал с грузом" }).click();

  const deliver = page.getByRole("button", { name: "Груз доставлен" });
  await deliver.click();
  await expect(page.getByText("Выберите файл.")).toBeVisible();
  const file = page.getByLabel("Фото или документ о вручении");
  await file.setInputFiles({ name: "act.txt", mimeType: "text/plain", buffer: Buffer.from("x") });
  await deliver.click();
  await expect(page.getByText("Подходят только PDF")).toBeVisible();
  await file.setInputFiles({ name: "act.pdf", mimeType: "application/pdf", buffer: Buffer.from("not a pdf") });
  await deliver.click();
  await expect(page.getByText("Содержимое файла не похоже")).toBeVisible();
  await file.setInputFiles({ name: "act.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.4") });
  await deliver.click();
  await expect(page.getByText("недоступен. Повторите позже")).toBeVisible();
  await deliver.click();
  await expect(page.getByText("Ждём, когда отправитель примет груз")).toBeVisible();
  await expect(page.getByRole("button", { name: "Подтверждение доставки" })).toBeVisible();
  expect(uploads).toBe(2);
  await context.route("https://files.test/**", route => route.fulfill({ body: "%PDF-1.4", headers: { "Content-Disposition": "attachment; filename=act.pdf" } }));
  const download = page.waitForEvent("download");
  await page.getByRole("button", { name: "Подтверждение доставки" }).click();
  expect((await download).suggestedFilename()).toBe("act.pdf");
  await expect(page.getByText("Ждём, когда отправитель примет груз")).toBeVisible();
  const delivered = { stopId: uuid("b2"), evidenceId: uuid("e9") };
  expect(sent).toEqual([["loaded", { stopId: uuid("b1") }, '"1"'], ["in-transit", null, '"2"'], ["delivered", delivered, '"3"'], ["delivered", delivered, '"3"']]);
});

test("a shipper accepts the cargo after a concurrent change", async ({ page, context }) => {
  let state: State = "Delivered";
  let version = 4;
  const matches: string[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /orders/${id}`) return route.fulfill({ json: asShipper(order(state, version)), headers: { ETag: `"${version}"` } });
      if (call === `GET /orders/${id}/history`) return route.fulfill({ json: { items: history(state), nextCursor: null } });
      if (call === `GET /cargo/${cargoId}`) return route.fulfill({ json: cargo, headers: { ETag: '"3"' } });
      if (call.endsWith("/reviews")) return route.fulfill({ json: rating });
      if (call === `POST /orders/${id}/close`) {
        matches.push(route.request().headers()["if-match"]);
        version++;
        if (matches.length === 1) return problem(route, 412, "PreconditionFailed");
        state = "Closed";
        return route.fulfill({ json: order(state).order, headers: { ETag: '"6"' } });
      }
      return problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/shipper/orders/${id}`);
  await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
  await expect(page.getByRole("link", { name: email })).toBeVisible();
  const accept = async () => {
    await page.getByRole("button", { name: "Принять груз" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Принять", exact: true }).click();
  };
  await accept();
  await expect(page.getByText("Заказ изменился")).toBeVisible();
  await accept();
  await expect(page.getByText("Завершён")).toBeVisible();
  await expect(page.getByText("Борис Второй")).toBeVisible();
  await expect(page.getByText("Телефон")).toHaveCount(0);
  await expect(page.getByRole("link", { name: email })).toHaveCount(0);
  await expect(page.getByText("Что дальше")).toHaveCount(0);
  expect(matches).toEqual(['"4"', '"5"']);
});

test("cancelling needs a reason and keeps it after a failure", async ({ page, context }) => {
  const bodies: unknown[] = [];
  await backend(context, {
    handle: (route, call) => {
      const cancelled = bodies.length > 1;
      if (call === `GET /orders/${id}`) return route.fulfill({ json: order(cancelled ? "Cancelled" : "Confirmed"), headers: { ETag: '"1"' } });
      if (call === `GET /orders/${id}/history`) {
        const [first] = history("Confirmed");
        return route.fulfill({ json: { items: cancelled ? [first, { ...first, version: "2", state: "Cancelled", reason: "Сломалась машина" }] : [first], nextCursor: null } });
      }
      if (call === `GET /trips/${tripId}`) return route.fulfill({ json: cancelled ? planned() : trip(0, "Planned"), headers: { ETag: '"1"' } });
      if (call === `POST /orders/${id}/cancel`) {
        bodies.push(route.request().postDataJSON());
        return bodies.length === 1 ? problem(route, 503, "ProviderUnavailable") : route.fulfill({ json: order("Cancelled").order, headers: { ETag: '"2"' } });
      }
      return problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/carrier/orders/${id}`);
  await expect(page.getByText("начните рейс")).toBeVisible();
  await page.getByRole("button", { name: "Отменить заказ" }).click();
  const dialog = page.getByRole("dialog");
  const submit = dialog.getByRole("button", { name: "Отменить заказ" });
  await submit.click();
  await expect(dialog.getByText("Напишите причину")).toBeVisible();
  await dialog.getByLabel("Причина").fill("Сломалась машина");
  await submit.click();
  await expect(dialog.getByText("Заказ остаётся в силе")).toBeVisible();
  await submit.click();
  await expect(page.getByText("Сломалась машина")).toBeVisible();
  await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
  await expect(page.getByRole("link", { name: email })).toHaveCount(0);
  expect(bodies).toEqual([{ reason: "Сломалась машина" }, { reason: "Сломалась машина" }]);
});

test("the open order drops contacts when the server withdraws access", async ({ page, context }) => {
  let allowed = true;
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /orders/${id}`) return allowed
        ? route.fulfill({ json: order("Confirmed", 1, { contact: { displayName: "Борис Второй", phone: null, email } }),
          headers: { ETag: '"1"' } })
        : problem(route, 403, "AccountSuspended");
      if (call.endsWith("/history")) return route.fulfill({ json: { items: history("Confirmed"), nextCursor: null } });
      return route.fulfill({ json: trip(0, "Planned") });
    },
  });
  await page.goto(`/carrier/orders/${id}`);
  await expect(page.getByText("не указан", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: email })).toBeVisible();
  allowed = false;
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await expect(page.getByText("Заказ не загрузился", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: email })).toHaveCount(0);
});

async function checkPage(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(results.violations).toEqual([]);
}
for (const side of ["carrier", "shipper"] as const) {
  test(`${side} orders fit 1280 px and pass accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const own = side === "carrier" ? order("InTransit", 3) : asShipper(order("Delivered", 4, { evidenceId: uuid("e9") }));
    const other = side === "carrier" ? asShipper(order("Confirmed")) : order("Confirmed");
    const closed = { ...own, order: { ...own.order, id: uuid("f9"), state: "Closed" as const } };
    await backend(context, {
      handle: (route, call) => route.fulfill({
        headers: { ETag: '"3"' }, json: call === "GET /orders/mine" ? { items: [closed, other, own], nextCursor: null } : call === `GET /orders/${id}` ? own
          : call.endsWith("/history") ? { items: history(own.order.state), nextCursor: null } : call.endsWith("/reviews") ? rating
          : call === `GET /cargo/${cargoId}` ? cargo : trip(2),
      }),
    });
    await page.goto(`/${side}/orders`);
    await expect(page.getByRole("link", { name: cargo.title })).toHaveCount(1);
    await checkPage(page);
    await page.getByRole("tab", { name: "Завершённые" }).click();
    await expect(page.getByRole("link", { name: cargo.title })).toHaveAttribute("href", `/${side}/orders/${uuid("f9")}`);
    await page.goto(`/${side}/orders/${id}`);
    await expect(page.getByRole("heading", { name: cargo.title })).toBeVisible();
    await expect(page.getByRole("button", { name: side === "carrier" ? "Груз доставлен" : "Принять груз" })).toBeVisible();
    await checkPage(page);
    for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768]]) {
      await page.setViewportSize({ width, height });
      await expect(page.getByRole("link", { name: email })).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    }
  });
}
