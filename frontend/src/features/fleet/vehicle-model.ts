import type { components } from "@/api/generated/waycargo-v1";
import { formatDecimal } from "@/lib/format";
import { decimal, decimalInput, integer, normalize, splitTags } from "@/lib/decimal-input";
import type { FormErrors } from "@/lib/use-form-errors";

type Schemas = components["schemas"];
export type Vehicle = Schemas["VehicleSpecSnapshot"];
type Size = Schemas["SizeMm"];

// The load calculation recognises only this exact value, so it is never typed by hand.
const box = "Box";
const MAX_INT = 2_147_483_647;
const MAX_MASS = 1_000_000;
const MAX_ROUTE_HEIGHT_MM = 4100;
const MAX_ROUTE_GROSS_KG = 40_000;

export type SizeForm = { length: string; width: string; height: string };
export type AxleForm = { x: string; tare: string; max: string };
export type VehicleFormValue = {
  box: boolean; bodyKind: string; maxPayloadKg: string; maxGrossKg: string; tareKg: string; interior: SizeForm; exterior: SizeForm;
  fullDoor: boolean; door: { left: string; bottom: string; width: string; height: string }; axles: AxleForm[];
  minCelsius: string; maxCelsius: string; tags: string;
};

const emptySize: SizeForm = { length: "", width: "", height: "" };
export const emptyAxle: AxleForm = { x: "", tare: "", max: "" };
const isBlank = (fields: Record<string, string>) => Object.values(fields).every(value => !value.trim());
const filledAxles = (form: VehicleFormValue) => form.axles.filter(axle => !isBlank(axle));

export const emptyVehicle: VehicleFormValue = {
  box: true, bodyKind: "", maxPayloadKg: "", maxGrossKg: "", tareKg: "", interior: emptySize, exterior: emptySize, fullDoor: true,
  door: { left: "", bottom: "", width: "", height: "" }, axles: [emptyAxle, emptyAxle], minCelsius: "", maxCelsius: "", tags: "",
};

const sizeInput = (size: Size | null): SizeForm =>
  size ? { length: String(size.lengthMm), width: String(size.widthMm), height: String(size.heightMm) } : emptySize;

export function toForm(vehicle: Vehicle): VehicleFormValue {
  const { door, interior, supports } = vehicle;
  const axles = supports.map(axle => ({ x: String(axle.xmm), tare: decimalInput(axle.tareReactionKg), max: decimalInput(axle.maxReactionKg) }));
  return {
    box: vehicle.bodyKind === box, bodyKind: vehicle.bodyKind === box ? "" : vehicle.bodyKind,
    maxPayloadKg: decimalInput(vehicle.maxPayloadKg), maxGrossKg: decimalInput(vehicle.maxGrossKg), tareKg: decimalInput(vehicle.tareKg),
    interior: sizeInput(interior), exterior: sizeInput(vehicle.exterior),
    fullDoor: !interior || !!door && door.leftMm === 0 && door.bottomMm === 0 && door.widthMm === interior.widthMm && door.heightMm === interior.heightMm,
    door: door ? { left: String(door.leftMm), bottom: String(door.bottomMm), width: String(door.widthMm), height: String(door.heightMm) } : emptyVehicle.door,
    axles: [...axles, emptyAxle, emptyAxle].slice(0, Math.max(2, axles.length)),
    minCelsius: decimalInput(vehicle.operatingRange?.minCelsius), maxCelsius: decimalInput(vehicle.operatingRange?.maxCelsius),
    tags: vehicle.tags.join(", "),
  };
}

// Masses are added in whole grams to keep them exact.
function grams(value: string): bigint {
  const [whole, fraction = ""] = normalize(value).split(".");
  return BigInt(whole + fraction.padEnd(3, "0"));
}
const mass = (value: string) => decimal(value, 3, 0.001, MAX_MASS);

// The server requires the empty mass to equal the sum over the axles, so known axles define it.
export function tareFromAxles(form: VehicleFormValue): string | undefined {
  const axles = filledAxles(form);
  if (!axles.length || !axles.every(axle => decimal(axle.tare, 3, 0, MAX_MASS))) return undefined;
  const total = axles.reduce((sum, axle) => sum + grams(axle.tare), 0n).toString().padStart(4, "0");
  return `${total.slice(0, -3)}.${total.slice(-3)}`;
}

const isSize = (size: SizeForm) => Object.values(size).every(side => integer(side, 1, MAX_INT));

export function validateVehicle(form: VehicleFormValue): FormErrors {
  const errors: FormErrors = {};
  if (!form.box && (!form.bodyKind.trim() || form.bodyKind.length > 100)) errors.bodyKind = "Опишите кузов, до 100 символов.";
  if (!mass(form.maxPayloadKg)) errors.maxPayloadKg = "Укажите вес в кг больше нуля.";
  if (!mass(form.maxGrossKg)) errors.maxGrossKg = "Укажите вес в кг больше нуля.";
  for (const name of ["interior", "exterior"] as const) {
    if (!isBlank(form[name]) && !isSize(form[name])) errors[name] = "Укажите все три размера целым числом.";
  }

  if (!form.fullDoor && !isBlank(form.door)) {
    const { left, bottom, width, height } = form.door;
    if (!integer(left, 0, MAX_INT) || !integer(bottom, 0, MAX_INT) || !integer(width, 1, MAX_INT) || !integer(height, 1, MAX_INT)) {
      errors.door = "Укажите все размеры проёма целым числом.";
    } else if (!isSize(form.interior)) errors.door = "Сначала укажите размеры грузового отсека.";
    else if (Number(normalize(left)) + Number(normalize(width)) > Number(normalize(form.interior.width)) ||
      Number(normalize(bottom)) + Number(normalize(height)) > Number(normalize(form.interior.height))) {
      errors.door = "Проём должен помещаться в заднюю стенку отсека.";
    }
  }

  const axles = filledAxles(form);
  if (!axles.every(axle => integer(axle.x, -MAX_INT, MAX_INT) && decimal(axle.tare, 3, 0, MAX_MASS) && mass(axle.max))) {
    errors.supports = "Заполните все три поля каждой оси или очистите их.";
  } else if (axles.some(axle => grams(axle.tare) > grams(axle.max))) {
    errors.supports = "Нагрузка пустой машины не может быть больше предельной.";
  } else if (new Set(axles.map(axle => Number(normalize(axle.x)))).size !== axles.length) errors.supports = "Оси не могут стоять в одном месте.";

  const summed = tareFromAxles(form);
  const tare = summed ?? form.tareKg;
  if (summed ? !mass(summed) : tare.trim() && !mass(tare)) errors[summed ? "supports" : "tareKg"] = "Вес пустой машины должен быть больше нуля.";
  else if (!errors.maxPayloadKg && !errors.maxGrossKg && !errors.supports &&
    grams(form.maxPayloadKg) + (tare.trim() ? grams(tare) : 0n) > grams(form.maxGrossKg)) {
    errors.maxGrossKg = "Меньше, чем вес пустой машины вместе с грузом.";
  }

  if (form.minCelsius.trim() || form.maxCelsius.trim()) {
    const [min, max] = [form.minCelsius, form.maxCelsius].map(value => decimal(value, 1, -100, 100));
    if (!min || !max || Number(min) > Number(max)) errors.operatingRange = "Укажите обе границы, первая не больше второй.";
  }
  const tags = splitTags(form.tags);
  if (tags.length > 32 || tags.some(tag => tag.length > 100)) errors.tags = "До 32 свойств, каждое до 100 символов.";
  return errors;
}

const sizeBody = (size: SizeForm): Size | null => isBlank(size) ? null : {
  lengthMm: Number(normalize(size.length)), widthMm: Number(normalize(size.width)), heightMm: Number(normalize(size.height)),
};

// Expects a form without validation errors.
export function toBody(form: VehicleFormValue): Schemas["VehicleSpecification"] {
  const interior = sizeBody(form.interior);
  const door = form.fullDoor
    ? interior && { leftMm: 0, bottomMm: 0, widthMm: interior.widthMm, heightMm: interior.heightMm }
    : isBlank(form.door) ? null : {
      leftMm: Number(normalize(form.door.left)), bottomMm: Number(normalize(form.door.bottom)),
      widthMm: Number(normalize(form.door.width)), heightMm: Number(normalize(form.door.height)),
    };
  return {
    bodyKind: form.box ? box : form.bodyKind.trim(), interior, door, exterior: sizeBody(form.exterior),
    maxPayloadKg: normalize(form.maxPayloadKg), maxGrossKg: normalize(form.maxGrossKg),
    tareKg: tareFromAxles(form) ?? (normalize(form.tareKg) || null),
    supports: filledAxles(form).map(axle => ({ xmm: Number(normalize(axle.x)), tareReactionKg: normalize(axle.tare), maxReactionKg: normalize(axle.max) })),
    operatingRange: form.minCelsius.trim() ? { minCelsius: normalize(form.minCelsius), maxCelsius: normalize(form.maxCelsius) } : null,
    tags: splitTags(form.tags),
  };
}

// What stops the server from building a truck route or calculating the load. Mirrors Routing and Packing.
export function vehicleGaps(vehicle: Vehicle): { route: string[]; load: string[] } {
  const route: string[] = [];
  if (!vehicle.exterior) route.push("внешние габариты");
  else if (vehicle.exterior.heightMm > MAX_ROUTE_HEIGHT_MM) route.push("высота не больше 4,1 м");
  if (Number(vehicle.maxGrossKg) > MAX_ROUTE_GROSS_KG) route.push("полная масса не больше 40 т");
  const load: string[] = [];
  if (vehicle.bodyKind !== box) load.push("прямоугольный фургон");
  if (!vehicle.interior) load.push("размеры грузового отсека");
  if (!vehicle.door) load.push("задний проём");
  if (vehicle.supports.length !== 2) load.push("нагрузка на две оси");
  return { route, load };
}

const metres = (millimetres: number) => formatDecimal(String(millimetres / 1000));
export const formatSize = (size: Size) => `${metres(size.lengthMm)} × ${metres(size.widthMm)} × ${metres(size.heightMm)} м`;
export const bodyLabel = (vehicle: Pick<Vehicle, "bodyKind">) => vehicle.bodyKind === box ? "Фургон" : vehicle.bodyKind;
export const vehicleTitle = (vehicle: Pick<Vehicle, "bodyKind" | "maxPayloadKg">) => `${bodyLabel(vehicle)}, ${formatDecimal(vehicle.maxPayloadKg)} кг`;
export const bodyVolume = (size: Size) => formatDecimal((size.lengthMm * size.widthMm * size.heightMm / 1e9).toFixed(1));
