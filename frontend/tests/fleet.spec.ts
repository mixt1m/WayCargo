import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import { emptyVehicle, tareFromAxles, toBody, toForm, validateVehicle, vehicleGaps, type Vehicle, type VehicleFormValue } from "../src/features/fleet/vehicle-model";
import { backend, problem } from "./backend";

const id = "019b0000-0000-7000-8000-0000000000d1";
const vehicle: Vehicle = {
  id, version: "2", driverId: "019b0000-0000-7000-8000-000000000001", active: true, bodyKind: "Box",
  interior: { lengthMm: 6200, widthMm: 2450, heightMm: 2400 }, door: { leftMm: 0, bottomMm: 0, widthMm: 2450, heightMm: 2400 },
  exterior: { lengthMm: 8500, widthMm: 2550, heightMm: 3600 }, maxPayloadKg: "5000.000", maxGrossKg: "12000.000", tareKg: "6500.500",
  supports: [{ xmm: -900, tareReactionKg: "3500.250", maxReactionKg: "5000.000" }, { xmm: 4200, tareReactionKg: "3000.250", maxReactionKg: "8000.000" }],
  operatingRange: { minCelsius: "-20.0", maxCelsius: "5.0" }, tags: ["продукты"],
};

test("the form keeps exact values of a vehicle", () => {
  const form = toForm(vehicle);
  expect(validateVehicle(form)).toEqual({});
  expect(form.fullDoor).toBe(true);
  expect(toBody(form)).toEqual({
    bodyKind: "Box", interior: vehicle.interior, door: vehicle.door, exterior: vehicle.exterior, maxPayloadKg: "5000", maxGrossKg: "12000",
    tareKg: "6500.500", supports: [{ xmm: -900, tareReactionKg: "3500.25", maxReactionKg: "5000" }, { xmm: 4200, tareReactionKg: "3000.25", maxReactionKg: "8000" }],
    operatingRange: { minCelsius: "-20", maxCelsius: "5" }, tags: ["продукты"],
  });
  const bare = { ...emptyVehicle, maxPayloadKg: "1500", maxGrossKg: "3 500" };
  expect(validateVehicle(bare)).toEqual({});
  expect(toBody(bare)).toMatchObject({ interior: null, door: null, exterior: null, tareKg: null, supports: [], operatingRange: null, tags: [] });
  expect(tareFromAxles({ ...bare, axles: [{ x: "0", tare: "0,1", max: "1" }, { x: "1", tare: "0,2", max: "1" }] })).toBe("0.300");
});

test("validation follows the rules of the server", () => {
  const form = toForm(vehicle);
  const errors = (change: Partial<VehicleFormValue>) => Object.keys(validateVehicle({ ...form, ...change }));
  const [front, rear] = form.axles;
  expect(errors({ maxGrossKg: "11500" })).toEqual(["maxGrossKg"]);
  expect(errors({ axles: [front, { ...rear, max: "" }] })).toEqual(["supports"]);
  expect(errors({ axles: [front, { ...rear, x: front.x }] })).toEqual(["supports"]);
  expect(errors({ axles: [front, { ...rear, tare: "9000" }] })).toEqual(["supports"]);
  expect(errors({ fullDoor: false, door: { left: "100", bottom: "0", width: "2400", height: "2400" } })).toEqual(["door"]);
  expect(errors({ interior: { length: "6200", width: "", height: "" } })).toEqual(["interior"]);
  expect(errors({ minCelsius: "10" })).toEqual(["operatingRange"]);
  expect(errors({ box: false })).toEqual(["bodyKind"]);
});

test("gaps name what planning needs", () => {
  expect(vehicleGaps(vehicle)).toEqual({ route: [], load: [] });
  const { route, load } = vehicleGaps({ ...vehicle, bodyKind: "Платформа", exterior: null, interior: null, door: null, supports: [], maxGrossKg: "44000" });
  expect(route).toHaveLength(2);
  expect(load).toHaveLength(4);
});

test("a vehicle is added and deactivated", async ({ page, context }) => {
  let sent: unknown;
  let active = true;
  let version = 2;
  const details = () => ({ json: { vehicle: { ...vehicle, active, version: String(version) }, eligible: false }, headers: { ETag: `"${version}"` } });
  await backend(context, {
    handle: (route, call) => {
      if (call === "POST /vehicles") {
        sent = route.request().postDataJSON();
        return route.fulfill({ status: 201, json: vehicle, headers: { ETag: '"2"' } });
      }
      if (call === `GET /vehicles/${id}`) return route.fulfill(details());
      if (call !== `POST /vehicles/${id}/deactivate`) return undefined;
      if (version === 2) {
        version = 3;
        return problem(route, 412, "PreconditionFailed");
      }
      if (version === 3) {
        version = 4;
        return problem(route, 409, "StateConflict");
      }
      active = false;
      return route.fulfill({ json: details().json.vehicle, headers: { ETag: '"4"' } });
    },
  });
  await page.goto("/carrier/fleet/new");
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page.getByLabel("Грузоподъёмность")).toBeFocused();
  await page.getByLabel("Грузоподъёмность").fill("5000");
  await page.getByLabel("Полная масса").fill("12000");
  const inside = page.getByRole("group", { name: "Грузовой отсек внутри" });
  for (const [side, value] of [["Длина", "6200"], ["Ширина", "2450"], ["Высота", "2400"]]) await inside.getByLabel(side).fill(value);
  for (const [axle, values] of [["Ось 1", ["-900", "3500,25", "5000"]], ["Ось 2", ["4200", "3000,25", "8000"]]] as const) {
    const row = page.getByRole("group", { name: axle });
    await row.getByLabel("Положение").fill(values[0]);
    await row.getByLabel("Нагрузка пустой").fill(values[1]);
    await row.getByLabel("Предельная").fill(values[2]);
  }
  await expect(page.getByText("6 500,5 кг")).toBeVisible();
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page).toHaveURL(`/carrier/fleet/${id}`);
  expect(sent).toMatchObject({ bodyKind: "Box", tareKg: "6500.500", door: vehicle.door, exterior: null });

  await page.getByRole("button", { name: "Отключить" }).click();
  const confirm = page.getByRole("dialog").getByRole("button", { name: "Отключить", exact: true });
  await confirm.click();
  await expect(page.getByText("изменили в другом окне")).toBeVisible();
  await confirm.click();
  await expect(page.getByText("везёт подтверждённые грузы")).toBeVisible();
});

for (const path of ["/carrier/fleet", "/carrier/fleet/new", `/carrier/fleet/${id}`, `/carrier/fleet/${id}/edit`]) {
  test(`${path} fits 1280 px and passes accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const poor = { ...vehicle, id: id.replace("d1", "d2"), exterior: null, supports: [] };
    const off = { ...vehicle, id: id.replace("d1", "d3"), active: false };
    await backend(context, {
      handle: (route, call) => call === "GET /vehicles/mine" ? route.fulfill({ json: { items: [vehicle, poor, off], nextCursor: null } })
        : call === `GET /vehicles/${id}` ? route.fulfill({ json: { vehicle: poor, eligible: false }, headers: { ETag: '"2"' } }) : undefined,
    });
    await page.goto(path);
    await expect(path.endsWith("new") || path.endsWith("edit") ? page.getByLabel("Грузоподъёмность") : page.getByText("Не хватает данных").first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
    const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(results.violations).toEqual([]);
  });
}
