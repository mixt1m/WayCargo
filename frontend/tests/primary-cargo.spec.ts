import { expect, test, type BrowserContext, type Page, type Route } from "@playwright/test";
import type { Application } from "../src/features/applications/application-model";
import type { CargoCard } from "../src/features/matching/matching-model";
import type { PrimaryCargoCalculation, PrimaryCargoRequest } from "../src/features/matching/matching-api";
import { backend, problem } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { departure, id as tripId, latestEnd, places, planned, uuid, vehicle } from "./trip-data";

const calculationId = uuid("a9");
const orderId = uuid("f9");
const offerId = uuid("b9");
const expiry = new Date(Date.now() + 15 * 60_000).toISOString();
const [origin, pickup, delivery] = [places.Moscow, places.Vladimir, places.Samara];
const catalog: CargoCard = {
  ...cargo,
  expiresAt: cargo.expiresAt!,
  pickup: { ...cargo.pickup, approximateLocation: pickup.location, timeZoneId: pickup.timeZoneId },
  delivery: { ...cargo.delivery, approximateLocation: delivery.location, timeZoneId: delivery.timeZoneId },
};
const request: PrimaryCargoRequest = { cargoId, vehicleId: vehicle.id, origin, departure, latestEnd, unavailable: [] };
const { plan } = planned();
const result: PrimaryCargoCalculation = {
  id: calculationId, validUntil: expiry, request,
  inputs: { cargoVersion: "2", vehicleVersion: "2", driverVersion: "1", driverDocumentId: uuid("01"),
    driverDocumentVersion: "1", vehicleDocumentId: uuid("02"), vehicleDocumentVersion: "1", routingRevision: "test", packingRevision: "test" },
  terms: { cargoId, vehicleId: vehicle.id, driverId: uuid("01"), shipperId: uuid("03"), price: cargo.price,
    pickup: cargo.pickup.window, delivery: cargo.delivery.window, termsHash: "terms" },
  proposedRoute: { ...plan!, stops: [
    plan!.stops[0],
    { ...plan!.stops[1], stop: { ...plan!.stops[1].stop, kind: "Pickup", cargoId, visit: { ...cargo.pickup, place: pickup } } },
    { ...plan!.stops[2], stop: { ...plan!.stops[2].stop, kind: "Delivery", cargoId } },
    { ...plan!.stops[2], stop: { ...plan!.stops[2].stop, id: uuid("a4") } },
  ] },
  packing: { algorithmVersion: "test", inputHash: "cargo", steps: [] },
  economics: { knownCosts: { amount: "0.00", currency: "RUB" }, afterKnownCosts: cargo.price, profit: null,
    missingCosts: ["Fuel", "Operating", "Driving", "ServiceWait", "Toll"] },
  warnings: ["DomesticRouteUnconfirmed"], planHash: "plan",
};
const pending: Application = {
  id: offerId, cargoId, state: "Pending", version: "1", tripId: null, orderId: null, driverId: uuid("01"), shipperId: uuid("03"),
  pickup: result.terms.pickup, delivery: result.terms.delivery, price: cargo.price, reason: null, expiresAt: expiry,
  primary: { vehicleId: vehicle.id, departure, latestEnd, pickupArrival: plan!.stops[1].arrival, deliveryDeparture: plan!.stops[2].departure },
};
const receipt = { id: calculationId, validUntil: expiry };
const calculate = "POST /primary-cargo-calculations";
const read = `GET /primary-cargo-calculations/${calculationId}`;

async function carrier(context: BrowserContext, handle?: (route: Route, call: string) => Promise<void> | undefined) {
  return backend(context, { roles: ["Driver"], handle: (route, call) => {
    const response = handle?.(route, call);
    if (response) return response;
    switch (call) {
      case "GET /trips/mine":
        return route.fulfill({ json: { items: [], nextCursor: null } });
      case "GET /cargo/published":
        return route.fulfill({ json: { items: [catalog], nextCursor: null } });
      case `GET /cargo/${cargoId}`:
        return route.fulfill({ json: cargo });
      case `GET /cargo/${cargoId}/published-details`:
        return route.fulfill({ json: { cargo: catalog, pickup, delivery, shipperDisplayName: "Отправитель",
          shipperReputation: { count: "0", average: null } } });
      case "GET /vehicles/mine":
        return route.fulfill({ json: { items: [vehicle, { ...vehicle, id: uuid("d2") }, { ...vehicle, id: uuid("d3"), active: false }], nextCursor: null } });
      case "GET /geo/suggestions":
        return route.fulfill({ json: [{ point: origin.location, label: origin.displayAddress, timeZoneId: origin.timeZoneId }] });
      case calculate:
        return route.fulfill({ json: receipt });
      case read:
        return route.fulfill({ json: result });
      default:
        return problem(route, 404, "NotFound");
    }
  } });
}

async function openForm(page: Page) {
  await page.getByRole("button", { name: /Подробнее о грузе/ }).click();
  const dialog = page.getByRole("dialog", { name: "Подробности груза" });
  await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
  const select = dialog.getByLabel("На чём едете");
  await expect(select.getByRole("option")).toHaveCount(3);
  await select.selectOption(vehicle.id);
  await dialog.getByLabel("Адрес", { exact: true }).fill("Складская");
  await dialog.getByRole("button", { name: origin.displayAddress }).click();
  await dialog.getByLabel("Выезд", { exact: true }).fill("2027-03-01T09:00");
  await dialog.getByLabel("Закончить не позже").fill("2027-03-02T20:00");
  return dialog;
}

test("the default catalog works without trips and primary cargo can be calculated and submitted", async ({ page, context }) => {
  const bodies: PrimaryCargoRequest[] = [];
  const keys: string[] = [];
  const applications: unknown[] = [];
  const applicationKeys: string[] = [];
  const { calls } = await carrier(context, (route, call) => {
    if (call === calculate) {
      bodies.push(route.request().postDataJSON());
      keys.push(route.request().headers()["idempotency-key"]);
      if (keys.length === 1) return problem(route, 503, "ProviderUnavailable");
    }
    if (call === "POST /transport-applications") {
      applications.push(route.request().postDataJSON());
      applicationKeys.push(route.request().headers()["idempotency-key"]);
      if (applications.length === 1) return route.abort("connectionreset");
      return route.fulfill({ status: 201, json: pending });
    }
    if (call === "GET /transport-applications/mine") return route.fulfill({ json: { items: [pending], nextCursor: null } });
  });
  await page.goto("/carrier/matching");
  const all = page.getByRole("tab", { name: "Все грузы" });
  const tripTab = page.getByRole("tab", { name: "Подобрать к рейсу" });
  await expect(all).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("table", { name: "Опубликованные грузы" })).toBeVisible();
  expect(calls).not.toContain("GET /trips/mine");
  await all.focus();
  await page.keyboard.press("ArrowRight");
  await expect(tripTab).toHaveAttribute("aria-selected", "true");
  await expect(page.getByText("Нет рейса с маршрутом")).toBeVisible();
  await page.keyboard.press("ArrowLeft");
  await expect(all).toHaveAttribute("aria-selected", "true");
  const dialog = await openForm(page);
  const radius = dialog.getByLabel("Радиус поиска грузов, км");
  await expect(dialog.getByLabel("Режим завершения рейса")).toHaveValue("Flexible");
  await expect(radius).toHaveValue("25");
  await radius.fill("501");
  await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
  await expect(radius).toBeFocused();
  expect(bodies).toHaveLength(0);
  await radius.fill("175");
  await dialog.getByLabel("Допустимый дополнительный пробег, км").fill("85");
  await dialog.getByLabel("Допустимое дополнительное время, мин").fill("90");
  await dialog.getByLabel("Защитный интервал маршрута, мин").fill("15");
  await dialog.getByRole("button", { name: "Добавить перерыв" }).click();
  await dialog.getByLabel("Перерыв 1, начало").fill("2027-03-01T22:00");
  await dialog.getByLabel("Конец", { exact: true }).fill("2027-03-02T06:00");
  await dialog.getByText("Расходы на дорогу", { exact: true }).click();
  await dialog.getByLabel("Расход топлива, л на 100 км").fill("31,5");
  await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
  await expect(dialog.getByRole("alert")).toContainText("Сервис маршрутов временно недоступен");
  await dialog.getByRole("button", { name: "Повторить расчёт" }).click();
  const map = dialog.getByRole("region", { name: "Карта перевозки основного груза" });
  await expect(map.locator(".map-line")).toHaveCount(2);
  await expect(map.locator(".map-line.empty-leg")).toHaveCount(1);
  await expect(map.locator(".map-line.proposal")).toHaveCount(0);
  await expect(map.locator(".map-stop")).toHaveCount(3);
  await expect(dialog.getByText("Порожний участок до погрузки", { exact: false })).toBeVisible();
  await expect(dialog.getByRole("heading", { name: "Расписание перевозки" })).toBeVisible();
  await expect(dialog.getByText(origin.displayAddress)).toBeVisible();
  await expect(dialog.getByText(pickup.displayAddress)).toBeVisible();
  await expect(dialog.locator(".timeline li").filter({ hasText: "Выгрузка" }).getByText(delivery.displayAddress)).toBeVisible();
  await expect(dialog.locator(".timeline li").last()).toContainText("Финиш");
  await expect(dialog.getByText("Сумма после известных расходов")).toHaveCount(0);
  await expect(dialog.getByText("Нет данных для расчёта")).toBeVisible();
  await expect(dialog.getByText("Подробная разбивка расходов отсутствует.", { exact: false })).toBeVisible();
  await expect(dialog.getByText(/^0,00/)).toHaveCount(0);
  await expect(dialog.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
  expect(keys[0]).toBeTruthy();
  expect(keys[1]).toBe(keys[0]);
  expect(bodies).toEqual([0, 1].map(() => ({
    ...request, unavailable: [{ start: "2027-03-01T19:00:00.000Z", end: "2027-03-02T03:00:00.000Z" }],
    departure: "2027-03-01T06:00:00.000Z", latestEnd: "2027-03-02T16:00:00.000Z",
    searchSettings: { searchRadiusKm: 175, maxExtraMeters: "85000", maxExtraSeconds: "5400", frozenHorizonSeconds: "900",
      finishMode: "Flexible", maxFinishDistanceKm: 50 },
    costs: { litersPer100Km: "31.5", rubPerLiter: null, operatingRubPerKm: null, drivingRubPerHour: null, serviceWaitRubPerHour: null },
  })));
  expect(calls.filter(call => call.includes("/route"))).toEqual([]);
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(dialog.getByRole("button", { name: "Откликнуться" })).toBeVisible();
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await dialog.getByRole("button", { name: "Откликнуться" }).click();
  const confirmation = page.getByRole("dialog", { name: "Отправить отклик?" });
  await expect(confirmation).toContainText("не резервирует автомобиль");
  await confirmation.getByRole("button", { name: "Отправить" }).click();
  await expect(dialog.getByRole("alert")).toContainText("Нет связи с сервером");
  await dialog.getByRole("button", { name: "Откликнуться" }).click();
  await confirmation.getByRole("button", { name: "Отправить" }).click();
  await expect(dialog.getByText("Отклик отправлен", { exact: false })).toBeVisible();
  expect(applications).toEqual([{ primaryCalculationId: calculationId }, { primaryCalculationId: calculationId }]);
  expect(applicationKeys[0]).toBeTruthy();
  expect(applicationKeys[1]).toBe(applicationKeys[0]);
  await dialog.getByRole("link", { name: "«Мои отклики»" }).click();
  await expect(page.getByRole("row").last()).toContainText("Основной груз");
  await expect(page.getByRole("row").last()).toContainText("Ждёт ответа");
  await expect(page.getByRole("link", { name: "Открыть рейс" })).toHaveCount(0);
});

test("primary cargo shows the full trip and the server's service slot", async ({ page, context }) => {
  const [start, loading, ...tail] = result.proposedRoute.stops;
  const time = { drivingSeconds: "2700", waitingSeconds: "5340", serviceSeconds: "3600", otherSeconds: "0", totalSeconds: "11640" };
  await carrier(context, (route, call) => {
    if (call !== read) return;
    return route.fulfill({ json: {
      ...result, totalSeconds: time.totalSeconds,
      proposedRoute: { ...result.proposedRoute, metrics: { from: departure, isRemaining: false,
        distanceMeters: "1070500", time, toll: { amount: "0.00", currency: "RUB" } },
        stops: [start, { ...loading, arrival: "2027-03-01T01:31:00Z", departure: "2027-03-01T03:30:00Z",
          timing: { serviceStart: "2027-03-01T03:00:00Z", serviceEnd: "2027-03-01T03:30:00Z",
            serviceSeconds: "1800", waitingSeconds: "5340", windowWaitSeconds: "5340", slotWaitSeconds: "0" } }, ...tail] },
      economics: { ...result.economics, missingCosts: [], profit: result.terms.price,
        details: { knownTotal: result.economics.knownCosts, fuel: "0", operating: "0", driving: "0", serviceWait: "0", toll: "0", missingCosts: [] } },
    } });
  });
  await page.goto("/carrier/matching");
  const dialog = await openForm(page);
  await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
  await expect(dialog.getByText("Ожидание 1 ч 29 мин", { exact: false })).toBeVisible();
  await expect(dialog.getByText(/Прибытие .*04:31.*Отправление .*06:30/)).toBeVisible();
  await expect(dialog.getByText(/Обслуживание 30 мин.*начало .*06:00.*окончание .*06:30/)).toBeVisible();
  await expect(dialog.getByText("3 ч 14 мин", { exact: true })).toBeVisible();
  await expect(dialog.getByText("Расчётная прибыль")).toBeVisible();
  await dialog.getByText("Статьи расходов", { exact: true }).click();
  await expect(dialog.getByText("Платные дороги", { exact: true }).locator("..")).toContainText("0,00");
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
});

test("cancelling the calculation keeps the form and reuses the request key", async ({ page, context }) => {
  const keys: string[] = [];
  let release!: () => void;
  const pendingResponse = new Promise<void>(resolve => { release = resolve; });
  await carrier(context, (route, call) => {
    if (call !== calculate) return;
    keys.push(route.request().headers()["idempotency-key"]);
    return keys.length === 1
      ? pendingResponse.then(() => route.fulfill({ json: receipt }))
      : route.fulfill({ json: receipt });
  });
  await page.goto("/carrier/matching");
  const dialog = await openForm(page);
  const submit = dialog.getByRole("button", { name: "Рассчитать перевозку" });
  await submit.click();
  await expect.poll(() => keys.length).toBe(1);
  await dialog.getByRole("button", { name: "Отменить запрос" }).click();
  release();
  await expect(submit).toBeEnabled();
  await expect(dialog.getByLabel("Выезд", { exact: true })).toHaveValue("2027-03-01T09:00");
  await expect(dialog.getByRole("region", { name: "Карта перевозки основного груза" })).toHaveCount(0);
  await submit.click();
  await expect(dialog.getByRole("heading", { name: "Расписание перевозки" })).toBeVisible();
  expect(keys[1]).toBe(keys[0]);
});

test("busy vehicle and driver responses explain what to change", async ({ page, context }) => {
  let attempts = 0;
  await carrier(context, (route, call) => call === calculate ? problem(route, 409, ++attempts === 1 ? "VehicleBusy" : "DriverBusy") : undefined);
  await page.goto("/carrier/matching");
  const dialog = await openForm(page);
  await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
  await expect(dialog.getByRole("alert")).toContainText("Автомобиль занят");
  await dialog.getByRole("button", { name: "Повторить расчёт" }).click();
  await expect(dialog.getByRole("alert")).toContainText("У вас уже есть рейс");
  await expect(dialog.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

for (const invalidate of ["expiry", "version", "admission"] as const) {
  test(`an open calculation drops protected details on ${invalidate}`, async ({ page, context }) => {
    await page.clock.install();
    let stale = false;
    await carrier(context, (route, call) => stale && call === read
      ? invalidate === "admission" ? problem(route, 403, "Forbidden") : problem(route, 409, "StaleVersion") : undefined);
    await page.goto("/carrier/matching");
    const dialog = await openForm(page);
    await dialog.getByRole("button", { name: "Рассчитать перевозку" }).click();
    const map = dialog.getByRole("region", { name: "Карта перевозки основного груза" });
    await expect(map).toBeVisible();
    await dialog.getByRole("button", { name: "Откликнуться" }).click();
    stale = true;
    if (invalidate === "expiry") await page.clock.fastForward(15 * 60_000);
    else await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    await expect(dialog.getByText("Расчёт недоступен", { exact: true })).toBeVisible();
    await expect(map).toHaveCount(0);
    await expect(dialog.getByText(pickup.displayAddress)).toHaveCount(0);
    await expect(dialog.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
    await expect(page.getByRole("dialog", { name: "Отправить отклик?" })).toHaveCount(0);
    await dialog.getByRole("button", { name: "Новый расчёт" }).click();
    await expect(dialog.getByLabel("Выезд", { exact: true })).toHaveValue("2027-03-01T09:00");
  });
}

test("the shipper confirms primary terms and the carrier gets both links", async ({ page, context }) => {
  let approved = false;
  const approvedOffer = { ...pending, tripId, orderId, state: "Approved", version: "2" } satisfies Application;
  await backend(context, { handle: (route, call) => {
    if (call === "GET /cargo/mine") return route.fulfill({ json: { items: approved ? [] : [cargo], nextCursor: null } });
    if (call === `GET /cargo/${cargoId}/transport-applications`) return route.fulfill({ json: { items: [pending], nextCursor: null } });
    if (call === `GET /drivers/${pending.driverId}/reviews`) {
      return route.fulfill({ json: { items: [], nextCursor: null, average: null, count: "0" } });
    }
    if (call === `POST /transport-applications/${offerId}/approve`) {
      expect(route.request().headers()["if-match"]).toBe('"1"');
      expect(route.request().headers()["idempotency-key"]).toBeTruthy();
      approved = true;
      return route.fulfill({ status: 201, json: { id: orderId, tripId } });
    }
    if (call === "GET /transport-applications/mine") return route.fulfill({ json: { items: [approvedOffer], nextCursor: null } });
    if (call === `GET /cargo/${cargoId}`) return route.fulfill({ json: cargo });
    if (call === `GET /trips/${tripId}`) return route.fulfill({ json: planned() });
    return problem(route, 404, "NotFound");
  } });
  await page.goto("/shipper/applications");
  await expect(page.getByRole("table")).toContainText("Основной груз");
  await expect(page.getByRole("table")).toContainText("Погрузка и выгрузка по плану");
  await expect(page.getByRole("button", { name: "Отклонить" })).toBeEnabled();
  await page.getByRole("button", { name: "Принять" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog).toContainText("создастся рейс");
  await dialog.getByRole("button", { name: "Выбрать" }).click();
  await expect(page.getByRole("link", { name: "Открыть заказ" })).toHaveAttribute("href", `/shipper/orders/${orderId}`);
  await page.goto("/carrier/applications");
  await expect(page.getByRole("link", { name: "Открыть заказ" })).toHaveAttribute("href", `/carrier/orders/${orderId}`);
  await page.getByRole("link", { name: "Открыть рейс" }).click();
  await expect(page).toHaveURL(`/carrier/trips/${tripId}`);
});
