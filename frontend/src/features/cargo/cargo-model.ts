import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import { emptyPlace, placeError, toPlace, toPlaceForm, type PlaceForm } from "@/lib/place";
import { decimal, decimalInput, integer, normalize, splitTags } from "@/lib/decimal-input";
import type { FormErrors } from "@/lib/use-form-errors";
import { fromLocalInput, toLocalInput } from "@/lib/time-zones";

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

export type VisitForm = PlaceForm & { locality: string; start: string; end: string; serviceMinutes: string };

export type GroupForm = {
  key: string; id?: string; quantity: string; box: boolean; shape: string; length: string; width: string; height: string;
  volume: string; massKg: string; orientations: Orientation[]; stackable: boolean; maxTopMassKg: string; uniformMass: boolean;
  constraintsKnown: boolean; minCelsius: string; maxCelsius: string; tags: string; incompatibleTags: string;
};

export type CargoFormValue = {
  title: string; description: string; price: string; pickup: VisitForm; delivery: VisitForm; groups: GroupForm[];
};

const emptyVisit: VisitForm = { ...emptyPlace, locality: "", start: "", end: "", serviceMinutes: "30" };

export const emptyGroup = (): GroupForm => ({
  key: crypto.randomUUID(), quantity: "1", box: true, shape: "", length: "", width: "", height: "", volume: "", massKg: "",
  orientations: upright, stackable: false, maxTopMassKg: "", uniformMass: true, constraintsKnown: true, minCelsius: "",
  maxCelsius: "", tags: "", incompatibleTags: "",
});

export const emptyCargo = (): CargoFormValue => ({
  title: "", description: "", price: "", pickup: emptyVisit, delivery: emptyVisit, groups: [emptyGroup()],
});

function visitInput({ place, locality, window, serviceSeconds }: Schemas["CargoVisit"]): VisitForm {
  return {
    ...toPlaceForm(place), locality, start: toLocalInput(window.start, place.timeZoneId), end: toLocalInput(window.end, place.timeZoneId),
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

const validTags = (value: string) => splitTags(value).length <= 16 && splitTags(value).every(tag => tag.length <= 50);

function checkVisit(visit: VisitForm, path: "pickup" | "delivery", errors: FormErrors) {
  const address = placeError(visit);
  if (address) errors[`${path}.place.displayAddress`] = address;
  if (!visit.locality.trim() || visit.locality.length > 100) errors[`${path}.locality`] = "Укажите город или посёлок.";
  const start = fromLocalInput(visit.start, visit.timeZoneId);
  const end = fromLocalInput(visit.end, visit.timeZoneId);
  if (!start || !end) errors[`${path}.window`] = "Укажите начало и конец окна.";
  else if (start >= end) errors[`${path}.window`] = "Окно должно заканчиваться позже начала.";
  if (!integer(visit.serviceMinutes, 0, 1440)) errors[`${path}.serviceSeconds`] = "Целое число минут, до 1440.";
}

export function validateCargo(form: CargoFormValue): FormErrors {
  const errors = validateCharacteristics(form);
  if (form.description.length > 2000) errors.description = "Не больше 2000 символов.";
  if (!decimal(form.price, 2, 0.01, 1e9)) errors.price = "Укажите цену в рублях больше нуля.";
  checkVisit(form.pickup, "pickup", errors);
  checkVisit(form.delivery, "delivery", errors);
  if (!errors["pickup.window"] && !errors["delivery.window"] &&
    fromLocalInput(form.delivery.end, form.delivery.timeZoneId)! <= fromLocalInput(form.pickup.start, form.pickup.timeZoneId)!) {
    errors["delivery.window"] = "Выгрузка должна закончиться после начала погрузки.";
  }

  return errors;
}

function validateCharacteristics(form: CargoFormValue, requireTopMass = true): FormErrors {
  const errors: FormErrors = {};
  if (!form.title.trim() || form.title.length > 120) errors.title = "Укажите название, до 120 символов.";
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
    if (group.stackable && (requireTopMass || group.maxTopMassKg.trim()) && !decimal(group.maxTopMassKg, 3, 0, 1_000_000)) {
      add("maxTopMassKg", "Укажите, сколько кг можно поставить сверху.");
    }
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
    place: toPlace(visit),
    locality: visit.locality.trim(),
    window: { start: fromLocalInput(visit.start, visit.timeZoneId)!, end: fromLocalInput(visit.end, visit.timeZoneId)! },
    serviceSeconds: String(Number(normalize(visit.serviceMinutes)) * 60),
  };
}

function groupCharacteristics(group: GroupForm) {
  return {
    quantity: Number(normalize(group.quantity)), massKg: normalize(group.massKg),
    size: group.box ? {
      lengthMm: Number(normalize(group.length)), widthMm: Number(normalize(group.width)), heightMm: Number(normalize(group.height)),
    } : undefined,
    declaredVolumeM3: group.box ? null : normalize(group.volume),
    allowedOrientations: group.orientations, stackable: group.stackable,
    maxTopMassKg: group.stackable ? normalize(group.maxTopMassKg) || null : null, uniformMass: group.uniformMass,
    constraintsKnown: group.constraintsKnown,
    requiredTemperature: group.minCelsius.trim()
      ? { minCelsius: normalize(group.minCelsius), maxCelsius: normalize(group.maxCelsius) } : undefined,
  };
}

export function descriptionRequest(form: CargoFormValue): Schemas["CargoDescriptionRequest"] | undefined {
  if (Object.keys(validateCharacteristics(form, false)).length > 0) return undefined;
  return {
    title: form.title.trim(),
    groups: form.groups.map(group => ({ cuboid: group.box, ...groupCharacteristics(group) })),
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
      id: group.id ?? null, shape: group.box ? "Cuboid" : group.shape.trim(), ...groupCharacteristics(group),
      tags: splitTags(group.tags), incompatibleTags: splitTags(group.incompatibleTags),
    })),
  };
}

export function serverErrors(fields: string[]): FormErrors {
  return Object.fromEntries(fields.map(field => [field, field === "pickup.window"
    ? "Окно погрузки уже закончилось или заполнено неверно." : "Сервер не принял это значение."]));
}
