import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import { defaultTimeZone, fromLocalInput, toLocalInput } from "@/lib/time-zones";

type Schemas = components["schemas"];
export type CargoDetails = Schemas["CargoDetails"];
export type CargoState = Schemas["CargoState"];
type Orientation = Schemas["Orientation"];

export const cargoStates: Record<CargoState, { label: string; tone: Tone }> = {
  Draft: { label: "Черновик", tone: "neutral" },
  Published: { label: "Опубликован", tone: "accent" },
  Assigned: { label: "Перевозчик выбран", tone: "warning" },
  Completed: { label: "Доставлен", tone: "success" },
  Cancelled: { label: "Отменён", tone: "danger" },
  Expired: { label: "Срок истёк", tone: "danger" },
};

export const isEditable = (state: CargoState) => state === "Draft" || state === "Published" || state === "Expired";
export const isPublishable = (state: CargoState) => state === "Draft" || state === "Expired";
export const isCancellable = (state: CargoState) => state === "Draft" || state === "Published";

// Orientation letters name the cargo side laid along the length, width and height of the body.
const upright: Orientation[] = ["XYZ", "YXZ"];
const anySide: Orientation[] = ["XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX"];
export const canTip = (group: GroupForm) => group.orientations.length === anySide.length;
export const tipping = (allowed: boolean) => allowed ? anySide : upright;

export type VisitForm = {
  address: string; locality: string; latitude: string; longitude: string; timeZoneId: string;
  start: string; end: string; serviceMinutes: string;
};

export type GroupForm = {
  key: string; id?: string; quantity: string; box: boolean; shape: string; length: string; width: string; height: string;
  volume: string; massKg: string; orientations: Orientation[]; stackable: boolean; maxTopMassKg: string; uniformMass: boolean;
  constraintsKnown: boolean; minCelsius: string; maxCelsius: string; tags: string; incompatibleTags: string;
};

export type CargoFormValue = {
  title: string; description: string; price: string; pickup: VisitForm; delivery: VisitForm; groups: GroupForm[];
};

// Keys are the field paths of the API, so client and server messages land on the same inputs.
export type CargoErrors = Record<string, string>;

const emptyVisit: VisitForm = {
  address: "", locality: "", latitude: "", longitude: "", timeZoneId: defaultTimeZone, start: "", end: "", serviceMinutes: "30",
};

export const emptyGroup = (): GroupForm => ({
  key: crypto.randomUUID(), quantity: "1", box: true, shape: "", length: "", width: "", height: "", volume: "", massKg: "",
  orientations: upright, stackable: false, maxTopMassKg: "", uniformMass: true, constraintsKnown: true, minCelsius: "",
  maxCelsius: "", tags: "", incompatibleTags: "",
});

export const emptyCargo = (): CargoFormValue => ({
  title: "", description: "", price: "", pickup: emptyVisit, delivery: emptyVisit, groups: [emptyGroup()],
});

const decimalInput = (value: string | null | undefined) =>
  value ? (value.includes(".") ? value.replace(/\.?0+$/, "") : value).replace(".", ",") : "";

function visitInput({ place, locality, window, serviceSeconds }: Schemas["CargoVisit"]): VisitForm {
  return {
    address: place.displayAddress, locality, latitude: String(place.location.latitude), longitude: String(place.location.longitude),
    timeZoneId: place.timeZoneId, start: toLocalInput(window.start, place.timeZoneId), end: toLocalInput(window.end, place.timeZoneId),
    serviceMinutes: String(Math.round(Number(serviceSeconds) / 60)),
  };
}

export function toForm(cargo: CargoDetails): CargoFormValue {
  return {
    title: cargo.title, description: cargo.description ?? "", price: decimalInput(cargo.price.amount),
    pickup: visitInput(cargo.pickup), delivery: visitInput(cargo.delivery),
    groups: cargo.groups.map(group => {
      const box = group.shape === "Cuboid";
      return {
        key: group.id, id: group.id, quantity: String(group.quantity), box, shape: box ? "" : group.shape,
        length: String(group.size?.lengthMm ?? ""), width: String(group.size?.widthMm ?? ""), height: String(group.size?.heightMm ?? ""),
        volume: decimalInput(group.declaredVolumeM3), massKg: decimalInput(group.massKg), orientations: group.allowedOrientations,
        stackable: group.stackable, maxTopMassKg: decimalInput(group.maxTopMassKg), uniformMass: group.uniformMass,
        constraintsKnown: group.constraintsKnown, minCelsius: decimalInput(group.requiredTemperature?.minCelsius),
        maxCelsius: decimalInput(group.requiredTemperature?.maxCelsius), tags: group.tags.join(", "),
        incompatibleTags: group.incompatibleTags.join(", "),
      };
    }),
  };
}

const normalize = (value: string) => value.replace(/\s/g, "").replace(",", ".");

// Returns the exact decimal text; numbers are used only to compare with limits.
function decimal(value: string, scale: number, min: number, max: number): string | undefined {
  const text = normalize(value);
  const match = /^-?\d{1,12}(?:\.(\d+))?$/.exec(text);
  return match && (match[1]?.length ?? 0) <= scale && Number(text) >= min && Number(text) <= max ? text : undefined;
}

const integer = (value: string, min: number, max: number) => decimal(value, 0, min, max);
const splitTags = (value: string) => value.split(",").map(tag => tag.trim()).filter(Boolean);
const validTags = (value: string) => splitTags(value).length <= 16 && splitTags(value).every(tag => tag.length <= 50);

function checkVisit(visit: VisitForm, path: "pickup" | "delivery", errors: CargoErrors) {
  const placed = decimal(visit.latitude, 20, -90, 90) && decimal(visit.longitude, 20, -180, 180);
  if (!visit.address.trim() || visit.address.length > 300) errors[`${path}.place.displayAddress`] = "Укажите полный адрес.";
  else if (!placed) errors[`${path}.place.displayAddress`] = "Выберите адрес из списка или укажите координаты.";
  if (!visit.locality.trim() || visit.locality.length > 100) errors[`${path}.locality`] = "Укажите город или посёлок.";
  const start = fromLocalInput(visit.start, visit.timeZoneId);
  const end = fromLocalInput(visit.end, visit.timeZoneId);
  if (!start || !end) errors[`${path}.window`] = "Укажите начало и конец окна.";
  else if (start >= end) errors[`${path}.window`] = "Окно должно заканчиваться позже начала.";
  if (!integer(visit.serviceMinutes, 0, 1440)) errors[`${path}.serviceSeconds`] = "Целое число минут, до 1440.";
}

export function validateCargo(form: CargoFormValue): CargoErrors {
  const errors: CargoErrors = {};
  if (!form.title.trim() || form.title.length > 120) errors.title = "Укажите название, до 120 символов.";
  if (form.description.length > 2000) errors.description = "Не больше 2000 символов.";
  if (!decimal(form.price, 2, 0.01, 1e9)) errors.price = "Укажите цену в рублях больше нуля.";
  checkVisit(form.pickup, "pickup", errors);
  checkVisit(form.delivery, "delivery", errors);
  if (!errors["pickup.window"] && !errors["delivery.window"] &&
    fromLocalInput(form.delivery.end, form.delivery.timeZoneId)! <= fromLocalInput(form.pickup.start, form.pickup.timeZoneId)!) {
    errors["delivery.window"] = "Выгрузка должна закончиться после начала погрузки.";
  }

  let pieces = 0;
  form.groups.forEach((group, index) => {
    const path = `groups[${index}]`;
    const add = (field: string, message: string) => { errors[`${path}.${field}`] = message; };
    if (integer(group.quantity, 1, 500)) pieces += Number(normalize(group.quantity));
    else add("quantity", "От 1 до 500.");
    if (!decimal(group.massKg, 3, 0.001, 100_000)) add("massKg", "Вес одного места в кг, больше нуля.");
    if (group.box) {
      if (![group.length, group.width, group.height].every(side => integer(side, 1, 30_000))) {
        add("size", "Укажите все размеры целым числом, до 30 000 мм.");
      }
    } else {
      if (!group.shape.trim() || group.shape.length > 32) add("shape", "Опишите форму, до 32 символов.");
      if (!decimal(group.volume, 9, 0.000000001, 1000)) add("declaredVolumeM3", "Объём одного места в м³, больше нуля.");
    }
    // Without this limit the load calculation cannot place anything on top and refuses the cargo.
    if (group.stackable && !decimal(group.maxTopMassKg, 3, 0, 1_000_000)) add("maxTopMassKg", "Укажите, сколько кг можно поставить сверху.");
    if (group.minCelsius.trim() || group.maxCelsius.trim()) {
      const [min, max] = [group.minCelsius, group.maxCelsius].map(value => decimal(value, 1, -60, 60));
      if (!min || !max || Number(min) > Number(max)) add("requiredTemperature", "Укажите обе границы от −60 до 60 °C.");
    }
    if (!validTags(group.tags)) add("tags", "До 16 свойств, каждое до 50 символов.");
    if (!validTags(group.incompatibleTags)) add("incompatibleTags", "До 16 свойств, каждое до 50 символов.");
  });
  if (pieces > 500) errors.groups = "В одном грузе может быть до 500 мест.";
  return errors;
}

function visitBody(visit: VisitForm): Schemas["CargoVisit"] {
  return {
    place: {
      displayAddress: visit.address.trim(), timeZoneId: visit.timeZoneId,
      location: { latitude: Number(normalize(visit.latitude)), longitude: Number(normalize(visit.longitude)) },
    },
    locality: visit.locality.trim(),
    window: { start: fromLocalInput(visit.start, visit.timeZoneId)!, end: fromLocalInput(visit.end, visit.timeZoneId)! },
    serviceSeconds: String(Number(normalize(visit.serviceMinutes)) * 60),
  };
}

// Expects a form without validation errors.
export function toBody(form: CargoFormValue) {
  const [rubles, kopecks = ""] = normalize(form.price).split(".");
  return {
    title: form.title.trim(), description: form.description.trim() || null,
    price: { amount: `${rubles}.${kopecks.padEnd(2, "0")}`, currency: "RUB" as const },
    pickup: visitBody(form.pickup), delivery: visitBody(form.delivery),
    groups: form.groups.map(group => ({
      id: group.id ?? null, quantity: Number(normalize(group.quantity)), shape: group.box ? "Cuboid" : group.shape.trim(),
      size: group.box ? {
        lengthMm: Number(normalize(group.length)), widthMm: Number(normalize(group.width)), heightMm: Number(normalize(group.height)),
      } : undefined,
      declaredVolumeM3: group.box ? null : normalize(group.volume), massKg: normalize(group.massKg),
      allowedOrientations: group.orientations, stackable: group.stackable,
      maxTopMassKg: group.stackable ? normalize(group.maxTopMassKg) : null, uniformMass: group.uniformMass,
      constraintsKnown: group.constraintsKnown,
      requiredTemperature: group.minCelsius.trim()
        ? { minCelsius: normalize(group.minCelsius), maxCelsius: normalize(group.maxCelsius) } : undefined,
      tags: splitTags(group.tags), incompatibleTags: splitTags(group.incompatibleTags),
    })),
  };
}

export function serverErrors(fields: string[]): CargoErrors {
  return Object.fromEntries(fields.map(field => [field, field === "pickup.window"
    ? "Окно погрузки уже закончилось или заполнено неверно." : "Сервер не принял это значение."]));
}
