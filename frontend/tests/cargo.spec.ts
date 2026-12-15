import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { descriptionRequest, emptyCargo, toBody, toForm, validateCargo, type CargoDetails, type CargoFormValue } from "../src/features/cargo/cargo-model";
import { cargoGroupConditions } from "../src/features/cargo/cargo-group-conditions";
import { formatDecimal, formatWindow } from "../src/lib/format";
import { fromLocalInput, toLocalInput } from "../src/lib/time-zones";
import { backend, problem } from "./backend";

const id = "019b0000-0000-7000-8000-0000000000c1";
const day = (offset: number) => new Date(Date.now() + offset * 86_400_000).toISOString().slice(0, 10);
const cargo: CargoDetails = {
  id, version: "3", state: "Draft", title: "Мебель на паллетах", description: null, assignedOrderId: null,
  createdAt: "2026-12-01T08:00:00Z", publishedAt: null, expiresAt: null, price: { amount: "24800.50", currency: "RUB" },
  pickup: {
    locality: "Казань", serviceSeconds: "1800",
    place: { displayAddress: "Казань, ул. Примерная, 1", location: { latitude: 55.7887, longitude: 49.1221 }, timeZoneId: "Europe/Moscow" },
    window: { start: `${day(3)}T06:00:00Z`, end: `${day(4)}T06:00:00Z` },
  },
  delivery: {
    locality: "Омск", serviceSeconds: "2700",
    place: { displayAddress: "Омск, ул. Примерная, 2", location: { latitude: 54.98, longitude: 73.37 }, timeZoneId: "Asia/Omsk" },
    window: { start: `${day(5)}T03:00:00Z`, end: `${day(6)}T03:00:00Z` },
  },
  groups: [{
    id: "019b0000-0000-7000-8000-0000000000a1", pieceIds: ["019b0000-0000-7000-8000-0000000000b1"], quantity: 1, shape: "Cuboid",
    size: { lengthMm: 1200, widthMm: 800, heightMm: 1000 }, massKg: "250.500", volumeM3: "0.960000000", declaredVolumeM3: null,
    allowedOrientations: ["XYZ", "YXZ"], stackable: true, maxTopMassKg: "300.000", uniformMass: true, constraintsKnown: true,
    requiredTemperature: { minCelsius: "-5.0", maxCelsius: "10.5" }, tags: ["мебель"], incompatibleTags: [],
  }],
  pieceCount: 1, totalMassKg: "250.500", totalVolumeM3: "0.960000000",
};

test("cargo place conditions describe the actual packing orientations", () => {
  const group = cargo.groups[0];
  const describe = (allowedOrientations: typeof group.allowedOrientations) =>
    cargoGroupConditions({ ...group, allowedOrientations });
  const all = ["XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX"] as const;
  expect(describe([...all])).toContain("Можно поворачивать на любую сторону");
  expect(describe(["YXZ", "XYZ"])).toContain("Не кантовать. Можно поворачивать горизонтально");
  expect(describe(["XYZ"])).toContain("Только исходное положение");
  const dimensions = ["1200 × 800 × 1000", "1200 × 1000 × 800", "800 × 1200 × 1000",
    "800 × 1000 × 1200", "1000 × 1200 × 800", "1000 × 800 × 1200"];
  all.forEach((value, index) => {
    expect(describe(index === 0 ? ["XYZ", "XZY"] : [value])).toContain(`${dimensions[index]} мм`);
  });
  expect(cargoGroupConditions({ ...group, size: null, allowedOrientations: ["YZX"] }))
    .toContain("ширина вдоль кузова, высота поперёк, длина по вертикали");
});

test("cargo place conditions distinguish unknown top mass from zero", () => {
  const group = cargo.groups[0];
  expect(cargoGroupConditions(group)).toContain("Допустимая нагрузка сверху: 300 кг");
  expect(cargoGroupConditions({ ...group, stackable: false, maxTopMassKg: null })).toContain("Штабелирование запрещено");
  expect(cargoGroupConditions({ ...group, maxTopMassKg: null })).toContain("нагрузка сверху не указана");
  expect(cargoGroupConditions({ ...group, maxTopMassKg: "0" })).toContain("нагрузка сверху: 0 кг");
  expect(descriptionRequest(toForm({ ...cargo, groups: [{ ...group, maxTopMassKg: null }] }))?.groups[0].maxTopMassKg).toBeNull();
});

for (const viewport of [{ width: 1920, height: 1080 }, { width: 1440, height: 900 },
  { width: 1366, height: 768 }, { width: 1280, height: 800 }]) {
  test(`description can be reviewed and edited at ${viewport.width}×${viewport.height}`, async ({ page, context }) => {
    let generated = 0;
    let saved: unknown;
    await backend(context, { handle: (route, call) => {
      if (call === `GET /cargo/${id}`) return route.fulfill({ json: { ...cargo, description: "Прежний текст" }, headers: { ETag: '"3"' } });
      if (call === "POST /ai/cargo-description") {
        generated++;
        const body = route.request().postDataJSON();
        expect(Object.keys(body).sort()).toEqual(["groups", "title"]);
        expect(body.groups[0]).toMatchObject({ massKg: "250.5", cuboid: true, constraintsKnown: true });
        expect(body.groups[0]).not.toHaveProperty("tags");
        expect(body.groups[0]).not.toHaveProperty("id");
        return route.fulfill({ json: { description: "Одно грузовое место на паллете." } });
      }
      if (call === `PATCH /cargo/${id}`) {
        saved = route.request().postDataJSON();
        return route.fulfill({ json: cargo });
      }
    } });
    await page.setViewportSize(viewport);
    await page.goto(`/shipper/cargo/${id}/edit`);
    const description = page.getByLabel("Описание", { exact: true });
    await expect(page.getByText(/будут переданы сервису GigaChat/)).toBeVisible();
    await page.getByRole("button", { name: "Сгенерировать описание" }).click();
    await expect(page.getByText("Одно грузовое место на паллете.")).toBeVisible();
    await expect(description).toHaveValue("Прежний текст");
    await page.getByRole("button", { name: "Заменить описание" }).click();
    await expect(description).toHaveValue("Одно грузовое место на паллете.");
    await expect(page.getByText("Описание создано ИИ. Проверьте его перед публикацией")).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(viewport.width);
    await description.fill("Одно место. Текст проверен.");
    await page.getByRole("button", { name: "Сохранить", exact: true }).click();
    await expect(page).toHaveURL(`/shipper/cargo/${id}`);
    expect(saved).toMatchObject({ description: "Одно место. Текст проверен." });
    expect(generated).toBe(1);
  });
}

test("changed characteristics discard a pending description, even after reverting the edit", async ({ page, context }) => {
  let release: () => void = () => {};
  const pending = new Promise<void>(resolve => { release = resolve; });
  let started = 0;
  await backend(context, { handle: (route, call) => {
    if (call === `GET /cargo/${id}`) return route.fulfill({ json: { ...cargo, description: "Ручной текст" }, headers: { ETag: '"3"' } });
    if (call === "POST /ai/cargo-description") {
      started++;
      const description = started === 1 ? "Устаревший ответ" : "Актуальный ответ";
      return pending.then(() => route.fulfill({ json: { description } }));
    }
  } });
  await page.goto(`/shipper/cargo/${id}/edit`);
  const generate = page.getByRole("button", { name: "Сгенерировать описание" });
  await generate.click();
  await expect(page.getByRole("button", { name: "Генерируем описание…" })).toBeDisabled();
  await expect.poll(() => started).toBe(1);
  const title = page.getByLabel("Название");
  await title.fill("Новые характеристики");
  await expect(generate).toBeEnabled();
  await title.fill(cargo.title);
  release();
  await generate.click();
  await expect(page.getByText("Актуальный ответ")).toBeVisible();
  await expect(page.getByText("Устаревший ответ")).toHaveCount(0);
  await expect(page.getByLabel("Описание", { exact: true })).toHaveValue("Ручной текст");
});

test("a new cargo can be saved with manual text when generation is disabled", async ({ page, context }) => {
  let saved: unknown;
  await backend(context, { handle: (route, call) => {
    if (call === "GET /geo/suggestions") return route.fulfill({ json: [{
      point: cargo.pickup.place.location, label: cargo.pickup.place.displayAddress, region: "Татарстан", countryCode: "ru",
      kind: "building", confidence: 1, timeZoneId: "Europe/Moscow", providerPlaceId: "place-1",
    }] });
    if (call === "POST /ai/cargo-description") return problem(route, 503, "ProviderUnavailable");
    if (call === "POST /cargo") {
      saved = route.request().postDataJSON();
      return route.fulfill({ status: 201, json: cargo, headers: { ETag: '"3"' } });
    }
    if (call === `GET /cargo/${id}`) return route.fulfill({ json: cargo, headers: { ETag: '"3"' } });
  } });
  await page.goto("/shipper/cargo/new");
  const generate = page.getByRole("button", { name: "Сгенерировать описание" });
  await expect(generate).toBeDisabled();
  await page.getByLabel("Название").fill(cargo.title);
  const description = page.getByLabel("Описание", { exact: true });
  await description.fill("Введено вручную");
  const places = page.getByRole("group", { name: "Группа грузовых мест 1" });
  await places.getByLabel("Вес, кг").fill("250,5");
  for (const [label, value] of [["Длина", "1200"], ["Ширина", "800"], ["Высота", "1000"]]) await places.getByLabel(label).fill(value);
  await generate.click();
  await expect(page.getByText(/Генерация сейчас недоступна/)).toBeVisible();
  await expect(description).toHaveValue("Введено вручную");
  await page.getByLabel("Цена перевозки").fill("24800,50");
  await fillVisit(page, "Погрузка", 3, 4);
  await fillVisit(page, "Выгрузка", 5, 6);
  await page.getByRole("button", { name: "Сохранить черновик" }).click();
  await expect(page).toHaveURL(`/shipper/cargo/${id}`);
  expect(saved).toMatchObject({ description: "Введено вручную" });
});

test("windows are converted with the zone of the place", () => {
  expect(fromLocalInput("2026-12-15T09:00", "Asia/Omsk")).toBe("2026-12-15T03:00:00.000Z");
  expect(toLocalInput("2026-12-15T22:30:00Z", "Asia/Vladivostok")).toBe("2026-12-16T08:30");
  expect(fromLocalInput("", "Europe/Moscow")).toBeUndefined();
  // Moscow moved from UTC+4 to UTC+3 on 26 October 2014.
  expect(fromLocalInput("2014-10-25T12:00", "Europe/Moscow")).toBe("2014-10-25T08:00:00.000Z");
  expect(fromLocalInput("2014-10-27T12:00", "Europe/Moscow")).toBe("2014-10-27T09:00:00.000Z");
  expect(formatWindow({ start: "2026-12-15T06:00:00Z", end: "2026-12-15T09:00:00Z" }, "Europe/Moscow")).toContain("09:00 – 12:00");
});

test("the form keeps exact decimals and unchanged fields", () => {
  const body = toBody(toForm(cargo));
  expect(validateCargo(toForm(cargo))).toEqual({});
  expect(body).toMatchObject({ price: { amount: "24800.50", currency: "RUB" }, delivery: { serviceSeconds: "2700" } });
  expect(Date.parse(body.pickup.window.start)).toBe(Date.parse(cargo.pickup.window.start));
  expect(body.groups[0]).toMatchObject({
    id: cargo.groups[0].id, massKg: "250.5", maxTopMassKg: "300", allowedOrientations: ["XYZ", "YXZ"],
    requiredTemperature: { minCelsius: "-5", maxCelsius: "10.5" },
  });
  expect(formatDecimal("12345678901234567.500").replace(/\s/g, " ")).toBe("12 345 678 901 234 567,5");
});

test("validation reports the fields the server would reject", () => {
  const form = toForm(cargo);
  const errors = (change: Partial<CargoFormValue>) => Object.keys(validateCargo({ ...form, ...change }));
  expect(errors({ price: "10,123" })).toEqual(["price"]);
  expect(errors({ price: "0" })).toEqual(["price"]);
  expect(errors({ pickup: { ...form.pickup, latitude: "" } })).toEqual(["pickup.place.displayAddress"]);
  expect(errors({ delivery: { ...form.delivery, start: "2020-01-01T10:00", end: "2020-01-02T10:00" } })).toEqual(["delivery.window"]);
  const [group] = form.groups;
  expect(errors({ groups: [{ ...group, maxTopMassKg: "" }] })).toEqual(["groups[0].maxTopMassKg"]);
  expect(errors({ groups: [{ ...group, quantity: "300" }, { ...group, quantity: "201" }] })).toEqual(["groups"]);
  expect(errors({ groups: [{ ...group, maxCelsius: "" }] })).toEqual(["groups[0].requiredTemperature"]);
  expect(Object.keys(validateCargo(emptyCargo()))).toContain("groups[0].size");
});

async function fillVisit(page: Page, name: string, from: number, to: number) {
  const visit = page.getByRole("group", { name });
  await visit.getByLabel("Адрес").fill("Казань, Примерная");
  await visit.getByRole("button", { name: /ул. Примерная, 1/ }).click();
  await expect(visit.getByText("Точка 55.7887, 49.1221")).toBeVisible();
  await visit.getByLabel("Город или посёлок").fill("Казань");
  await visit.getByLabel("Не раньше").fill(`${day(from)}T09:00`);
  await visit.getByLabel("Не позже").fill(`${day(to)}T09:00`);
}

test("a draft is created once even when the first answer is lost", async ({ page, context }) => {
  const keys: string[] = [];
  let sent: unknown;
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /geo/suggestions") {
        return route.fulfill({ json: [{
          point: cargo.pickup.place.location, label: cargo.pickup.place.displayAddress, region: "Татарстан", countryCode: "ru",
          kind: "building", confidence: 1, timeZoneId: "Europe/Moscow", providerPlaceId: "place-1",
        }] });
      }
      if (call === "POST /ai/cargo-description") return route.fulfill({ json: { description: "Мебель, одно грузовое место." } });
      if (call === "POST /cargo") {
        keys.push(route.request().headers()["idempotency-key"]);
        sent = route.request().postDataJSON();
        return keys.length === 1 ? route.abort() : route.fulfill({ status: 201, json: cargo, headers: { ETag: '"3"' } });
      }
      return call === `GET /cargo/${id}` ? route.fulfill({ json: cargo, headers: { ETag: '"3"' } }) : undefined;
    },
  });
  await page.goto("/shipper/cargo/new");
  await page.getByRole("button", { name: "Сохранить черновик" }).click();
  await expect(page.getByLabel("Название")).toBeFocused();
  await expect(page.getByText("Укажите название")).toBeVisible();
  await page.getByLabel("Название").fill(cargo.title);
  await expect(page.getByText("Укажите название")).toHaveCount(0);
  await page.getByLabel("Цена перевозки").fill("24 800,5");
  await fillVisit(page, "Погрузка", 3, 4);
  await fillVisit(page, "Выгрузка", 5, 6);
  const places = page.getByRole("group", { name: "Группа грузовых мест 1" });
  await places.getByLabel("Вес, кг").fill("250,5");
  for (const [side, value] of [["Длина", "1200"], ["Ширина", "800"], ["Высота", "1000"]]) await places.getByLabel(side).fill(value);

  await page.getByRole("button", { name: "Сгенерировать описание" }).click();
  await page.getByRole("button", { name: "Использовать описание" }).click();
  await page.getByRole("button", { name: "Сохранить черновик" }).click();
  await expect(page.getByText("Нет связи с сервером")).toBeVisible();
  await page.getByRole("button", { name: "Сохранить черновик" }).click();
  await expect(page).toHaveURL(`/shipper/cargo/${id}`);
  expect(keys).toHaveLength(2);
  expect(keys[0]).toBe(keys[1]);
  expect(sent).toMatchObject({ description: "Мебель, одно грузовое место.", price: { amount: "24800.50" },
    pickup: { place: { location: { latitude: 55.7887 } } }, groups: [{ massKg: "250.5" }] });
  await expect(page.getByText(/Не кантовать\. Можно поворачивать горизонтально/)).toBeVisible();
});

test("coordinates can be entered when the address search is down", async ({ page, context }) => {
  await backend(context, { handle: (route, call) => call.startsWith("GET /geo") ? problem(route, 503, "ProviderUnavailable") : undefined });
  await page.goto("/shipper/cargo/new");
  const visit = page.getByRole("group", { name: "Погрузка" });
  await visit.getByLabel("Адрес").fill("Казань, Примерная");
  await expect(visit.getByText("Поиск адреса не сработал")).toBeVisible();
  await visit.getByLabel("Широта").fill("55,7");
  await visit.getByLabel("Адрес").fill("Казань, Примерная, 1");
  await expect(visit.getByLabel("Широта")).toHaveValue("55,7");
});

test("publishing follows the current version", async ({ page, context }) => {
  let version = 3;
  let state: CargoDetails["state"] = "Draft";
  const answer = () => ({ json: { ...cargo, state, version: String(version), expiresAt: state === "Draft" ? null : cargo.pickup.window.end }, headers: { ETag: `"${version}"` } });
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /cargo/${id}`) return route.fulfill(answer());
      if (call !== `POST /cargo/${id}/publish`) return undefined;
      if (route.request().headers()["if-match"] !== `"${version}"`) return problem(route, 412, "PreconditionFailed");
      state = "Published";
      version++;
      return route.fulfill(answer());
    },
  });
  await page.goto(`/shipper/cargo/${id}`);
  await expect(page.getByText("от −5 до 10,5 °C")).toBeVisible();
  version = 4;
  await page.getByRole("button", { name: "Опубликовать" }).click();
  const submit = page.getByRole("dialog").getByRole("button", { name: "Опубликовать" });
  await page.getByLabel("Срок публикации груза").fill(`${day(20)}T09:00`);
  await submit.click();
  await expect(page.getByText("не позже конца погрузки")).toBeVisible();
  await page.getByLabel("Срок публикации груза").fill(`${day(3)}T09:00`);
  await submit.click();
  await expect(page.getByText("изменили в другом окне")).toBeVisible();
  await submit.click();
  await expect(page.getByText("Опубликован", { exact: true })).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);
});

test("the list filters by state and moves through cursors", async ({ page, context }) => {
  const queries: string[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call !== "GET /cargo/mine") return undefined;
      const query = new URL(route.request().url()).searchParams;
      queries.push(`${query.get("state") ?? ""}|${query.get("cursor") ?? ""}`);
      const second = query.get("cursor") === "next";
      return route.fulfill({ json: {
        items: query.get("state") ? [] : [{ ...cargo, title: second ? "Вторая страница" : cargo.title }],
        nextCursor: second || query.get("state") ? null : "next",
      } });
    },
  });
  await page.goto("/shipper/cargo");
  await page.getByRole("button", { name: "Далее" }).click();
  await expect(page.getByRole("link", { name: "Вторая страница" })).toBeVisible();
  await page.getByRole("button", { name: "Назад" }).click();
  await expect(page.getByRole("link", { name: cargo.title })).toBeVisible();
  await page.getByRole("tab", { name: "Черновики" }).click();
  await expect(page.getByText("Здесь пока пусто")).toBeVisible();
  expect(queries).toContain("|next");
  expect(queries.at(-1)).toBe("Draft|");
});

for (const path of ["/shipper/cargo", "/shipper/cargo/new", `/shipper/cargo/${id}`, `/shipper/cargo/${id}/edit`]) {
  test(`${path} fits 1280 px and passes accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await backend(context, {
      handle: (route, call) => call === "GET /cargo/mine" ? route.fulfill({ json: { items: [cargo], nextCursor: null } })
        : call === `GET /cargo/${id}` ? route.fulfill({ json: cargo, headers: { ETag: '"3"' } }) : undefined,
    });
    await page.goto(path);
    await expect(path.endsWith("new") || path.endsWith("edit") ? page.getByLabel("Название") : page.getByText(cargo.title).first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
    const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(results.violations).toEqual([]);
  });
}
