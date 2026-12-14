import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import type { Vehicle } from "@/features/fleet/vehicle-model";
import { decimal, decimalInput, integer, normalize } from "@/lib/decimal-input";
import { emptyPlace, placeError, toPlace, toPlaceForm, type PlaceForm } from "@/lib/place";
import { fromLocalInput, toLocalInput } from "@/lib/time-zones";
import type { FormErrors } from "@/lib/use-form-errors";

type Schemas = components["schemas"];
export type Trip = Schemas["Trip"];
export type TripListItem = Schemas["TripListItem"];
export type TripState = Schemas["TripState"];
export type StopKind = Schemas["StopKind"];
type CostName = keyof Schemas["CostProfile"];

export const MAX_STOPS = 20;
const MAX_MINUTES = 10_080;
const MAX_TRIP_MS = 365 * 86_400_000;
export const DEFAULT_SEARCH_RADIUS_KM = 25;
export const MIN_SEARCH_RADIUS_KM = 1;
export const MAX_SEARCH_RADIUS_KM = 500;
export const searchRadiusError = (value: string) => integer(value, MIN_SEARCH_RADIUS_KM, MAX_SEARCH_RADIUS_KM)
  ? undefined : "Введите целое число от 1 до 500 км.";

export const tripStates: Record<TripState, { label: string; tone: Tone }> = {
  Draft: { label: "Черновик", tone: "neutral" },
  Planned: { label: "Запланирован", tone: "accent" },
  Active: { label: "В пути", tone: "warning" },
  Completed: { label: "Завершён", tone: "success" },
  Cancelled: { label: "Отменён", tone: "danger" },
};

export const stopKinds: Record<StopKind, string> = {
  Start: "Старт", Waypoint: "Остановка", Break: "Отдых", Pickup: "Погрузка", Delivery: "Выгрузка", End: "Финиш",
};

export const originalFinishLabel = "Обязательная остановка в первоначальной конечной точке";

export function tripFinishes(trip: Trip) {
  const original = trip.input.stops.at(-1)!.visit.place;
  const current = trip.plan?.stops.at(-1)?.stop.visit.place ?? original;
  const moved = current.location.latitude !== original.location.latitude ||
    current.location.longitude !== original.location.longitude;
  const originalIndex = trip.plan?.stops.findIndex(({ stop }) => stop.id === trip.id && stop.kind === "Waypoint") ?? -1;
  return { original, current, moved, originalIndex };
}

export const costLabels: Record<CostName, string> = {
  litersPer100Km: "Расход топлива, л на 100 км", rubPerLiter: "Цена топлива, ₽ за литр", operatingRubPerKm: "Износ и обслуживание, ₽ за км",
  drivingRubPerHour: "Час за рулём, ₽", serviceWaitRubPerHour: "Час ожидания, ₽",
};
const costNames = Object.keys(costLabels) as CostName[];

export const isChangeable = (trip: Trip) => trip.state === "Draft" || trip.state === "Planned" || trip.state === "Active";
export const nextStop = (trip: Trip) => trip.plan?.stops.find(({ stop }) => stop.state !== "Completed");
export const completedStops = (trip: Trip) => trip.plan?.stops.filter(({ stop }) => stop.state === "Completed").length ?? 0;

// The current leg for a moving truck and the fullest one for a trip that has not started.
export function tripLoad(trip: Trip, vehicle: Vehicle): { percent: number; freeKg: string; freeM3?: string } | undefined {
  if (!trip.plan?.capacity.length || trip.state !== "Planned" && trip.state !== "Active") return undefined;
  const { capacity } = trip.plan;
  const volume = vehicle.interior && vehicle.interior.lengthMm * vehicle.interior.widthMm * vehicle.interior.heightMm / 1e9;
  const legs = trip.state === "Active" ? [capacity[Math.min(Math.max(completedStops(trip) - 1, 0), capacity.length - 1)]] : capacity;
  const loads = legs.map(({ remainingKg, remainingM3 }) => ({
    percent: Math.round(100 * Math.max(1 - Number(remainingKg) / Number(vehicle.maxPayloadKg), volume ? 1 - Number(remainingM3) / volume : 0)),
    freeKg: remainingKg, freeM3: volume ? remainingM3 : undefined,
  }));
  const fullest = loads.reduce((top, load) => load.percent > top.percent ? load : top);
  return { ...fullest, percent: Math.min(100, Math.max(0, fullest.percent)) };
}

export type StopForm = PlaceForm & {
  key: string; id: string | null; kind: StopKind; windowed: boolean; start: string; end: string; serviceMinutes: string;
};
export type RestForm = { key: string; start: string; end: string };
export type JourneyFormValue = {
  vehicleId: string; departure: string; latestEnd: string; unavailable: RestForm[]; costs: Record<CostName, string>;
};
export type SearchFormValue = {
  searchRadiusKm: string; extraKm: string; extraMinutes: string; frozenMinutes: string;
  finishMode: NonNullable<Schemas["TripFinishMode"]>; maxFinishDistanceKm: string;
};
export type TripFormValue = JourneyFormValue & SearchFormValue & { stops: StopForm[] };

export const emptyStop = (kind: StopKind): StopForm => ({
  ...emptyPlace, key: crypto.randomUUID(), id: null, kind, windowed: false, start: "", end: "",
  serviceMinutes: kind === "Start" || kind === "End" ? "0" : "30",
});
export const emptyRest = (): RestForm => ({ key: crypto.randomUUID(), start: "", end: "" });

export const emptyJourney = (vehicleId = ""): JourneyFormValue => ({
  vehicleId, departure: "", latestEnd: "", unavailable: [],
  costs: { litersPer100Km: "", rubPerLiter: "", operatingRubPerKm: "", drivingRubPerHour: "", serviceWaitRubPerHour: "" },
});

export const defaultSearchSettings: SearchFormValue = {
  searchRadiusKm: String(DEFAULT_SEARCH_RADIUS_KM), extraKm: "50", extraMinutes: "120", frozenMinutes: "30",
  finishMode: "Fixed", maxFinishDistanceKm: "50",
};

export const emptyTrip = (vehicleId = ""): TripFormValue => ({
  ...emptyJourney(vehicleId), ...defaultSearchSettings, stops: [emptyStop("Start"), emptyStop("End")],
});

const minutes = (seconds: string) => String(Math.round(Number(seconds) / 60));
const seconds = (value: string) => String(Number(normalize(value)) * 60);

export function toForm({ input }: Trip): TripFormValue {
  const [start, end] = [input.stops[0].visit.place.timeZoneId, input.stops.at(-1)!.visit.place.timeZoneId];
  return {
    vehicleId: input.vehicleId, departure: toLocalInput(input.departure, start), latestEnd: toLocalInput(input.latestEnd, end),
    stops: input.stops.map(({ id, kind, visit: { place, window, serviceSeconds } }) => {
      const windowed = Date.parse(window.start) !== Date.parse(input.departure) || Date.parse(window.end) !== Date.parse(input.latestEnd);
      return {
        ...toPlaceForm(place), key: id ?? crypto.randomUUID(), id, kind, windowed, serviceMinutes: minutes(serviceSeconds),
        start: windowed ? toLocalInput(window.start, place.timeZoneId) : "", end: windowed ? toLocalInput(window.end, place.timeZoneId) : "",
      };
    }),
    unavailable: input.unavailable.map(rest =>
      ({ key: crypto.randomUUID(), start: toLocalInput(rest.start, start), end: toLocalInput(rest.end, start) })),
    searchRadiusKm: String(input.searchRadiusKm ?? DEFAULT_SEARCH_RADIUS_KM),
    extraKm: decimalInput((Number(input.maxExtraMeters) / 1000).toFixed(3)) || "0",
    extraMinutes: minutes(input.maxExtraSeconds), frozenMinutes: minutes(input.frozenHorizonSeconds),
    finishMode: input.finishMode ?? "Fixed", maxFinishDistanceKm: String(input.maxFinishDistanceKm ?? 50),
    costs: Object.fromEntries(costNames.map(name => [name, decimalInput(input.costs?.[name])])) as TripFormValue["costs"],
  };
}

type Interval = { start: string; end: string };
function interval(form: Interval, timeZone: string): Interval | undefined {
  const [start, end] = [fromLocalInput(form.start, timeZone), fromLocalInput(form.end, timeZone)];
  return start && end && start < end ? { start, end } : undefined;
}

// Departure is local to the first stop, the deadline to the last one.
const journeyTime = ({ departure, latestEnd }: JourneyFormValue, zone: string, endZone: string) =>
  ({ departure: fromLocalInput(departure, zone), latestEnd: fromLocalInput(latestEnd, endZone) });

export function validateJourney(form: JourneyFormValue, zone: string, endZone: string,
  previousCosts?: JourneyFormValue["costs"]): FormErrors {
  const errors: FormErrors = {};
  if (!form.vehicleId) errors.vehicleId = "Выберите автомобиль.";
  const { departure, latestEnd } = journeyTime(form, zone, endZone);
  if (!departure) errors.departure = "Укажите дату и время выезда.";
  if (!latestEnd) errors.latestEnd = "Укажите, когда рейс должен закончиться.";
  else if (departure && departure >= latestEnd) errors.latestEnd = "Рейс должен закончиться позже выезда.";
  else if (departure && Date.parse(latestEnd) - Date.parse(departure) > MAX_TRIP_MS) errors.latestEnd = "Рейс не может длиться больше года.";
  const rests = form.unavailable.map(rest => interval(rest, zone));
  rests.forEach((rest, index) => {
    if (!rest) errors[`unavailable[${index}]`] = "Укажите начало и конец, конец позже начала.";
    else if (rests.slice(0, index).some(other => other && other.start < rest.end && rest.start < other.end)) {
      errors[`unavailable[${index}]`] = "Этот отдых пересекается с другим.";
    }
  });

  for (const name of costNames) {
    if (form.costs[name] !== previousCosts?.[name] && form.costs[name].trim() && !decimal(form.costs[name], 2, 0, 1e9)) {
      errors[`costs.${name}`] = "Число не меньше нуля, до двух знаков после запятой.";
    }
  }
  return errors;
}

export function validateTrip(form: TripFormValue, baseline?: TripFormValue): FormErrors {
  const zone = form.stops[0].timeZoneId;
  const endZone = form.stops.at(-1)!.timeZoneId;
  const errors = validateJourney(form, zone, endZone, baseline?.costs);
  if (baseline && form.stops === baseline.stops && form.unavailable === baseline.unavailable &&
    form.departure === baseline.departure && form.latestEnd === baseline.latestEnd && form.vehicleId === baseline.vehicleId) {
    // The edit request reuses the saved itinerary, whose precision can exceed that of the form.
    return { ...Object.fromEntries(Object.entries(errors).filter(([key]) => key.startsWith("costs."))),
      ...validateSearchSettings(form) };
  }
  const { departure, latestEnd } = journeyTime(form, zone, endZone);
  const inTrip = !errors.departure && !errors.latestEnd;

  form.stops.forEach((stop, index) => {
    const path = `stops[${index}].visit`;
    const place = placeError(stop);
    if (place) errors[`${path}.place.displayAddress`] = place;
    const previous = baseline?.stops.find(item => item.key === stop.key);
    if ((stop.serviceMinutes !== previous?.serviceMinutes || stop.kind !== previous?.kind) &&
      !integer(stop.serviceMinutes, stop.kind === "Break" ? 1 : 0, MAX_MINUTES)) {
      errors[`${path}.serviceSeconds`] = `Целое число минут, от ${stop.kind === "Break" ? 1 : 0} до ${MAX_MINUTES}.`;
    }
    if (!stop.windowed) return;
    const window = interval(stop, stop.timeZoneId);
    if (!window) errors[`${path}.window`] = "Укажите начало и конец, конец позже начала.";
    else if (inTrip && (window.end <= departure! || window.start >= latestEnd!)) errors[`${path}.window`] = "Это время не попадает в рейс.";
  });

  return { ...errors, ...validateSearchSettings(form) };
}

export function validateSearchSettings(form: SearchFormValue): FormErrors {
  const errors: FormErrors = {};
  const radiusError = searchRadiusError(form.searchRadiusKm);
  if (radiusError) errors.searchRadiusKm = radiusError;
  if (!decimal(form.extraKm, 3, 0, 10_000)) errors.maxExtraMeters = "От 0 до 10 000 км.";
  if (!integer(form.extraMinutes, 0, MAX_MINUTES)) errors.maxExtraSeconds = `Целое число минут, до ${MAX_MINUTES}.`;
  if (!integer(form.frozenMinutes, 0, MAX_MINUTES)) errors.frozenHorizonSeconds = `Целое число минут, до ${MAX_MINUTES}.`;
  if (form.finishMode === "Flexible" && !integer(form.maxFinishDistanceKm, 0, 500)) {
    errors.maxFinishDistanceKm = "Введите целое число от 0 до 500 км.";
  }
  return errors;
}

// Expects a form without validation errors.
export function journeyBody(form: JourneyFormValue, zone: string, endZone: string) {
  const { departure, latestEnd } = journeyTime(form, zone, endZone);
  return {
    vehicleId: form.vehicleId, departure: departure!, latestEnd: latestEnd!,
    unavailable: form.unavailable.map(rest => interval(rest, zone)!),
    costs: Object.fromEntries(costNames.map(name => [name, normalize(form.costs[name]) || null])) as Schemas["CostProfile"],
  };
}

export function searchSettingsBody(form: SearchFormValue) {
  return {
    searchRadiusKm: Number(form.searchRadiusKm),
    maxExtraMeters: String(Math.round(Number(normalize(form.extraKm)) * 1000)),
    maxExtraSeconds: seconds(form.extraMinutes), frozenHorizonSeconds: seconds(form.frozenMinutes),
    finishMode: form.finishMode,
    maxFinishDistanceKm: integer(form.maxFinishDistanceKm, 0, 500) ? Number(form.maxFinishDistanceKm) : undefined,
  };
}

export function toBody(form: TripFormValue): Schemas["TripInput"] {
  const journey = journeyBody(form, form.stops[0].timeZoneId, form.stops.at(-1)!.timeZoneId);
  const { departure, latestEnd } = journey;
  return {
    ...journey,
    stops: form.stops.map(stop => ({
      id: stop.id, kind: stop.kind, visit: {
        place: toPlace(stop), serviceSeconds: seconds(stop.serviceMinutes),
        window: stop.windowed ? interval(stop, stop.timeZoneId)! : { start: departure, end: latestEnd },
      },
    })),
    ...searchSettingsBody(form),
  };
}

// Date controls show minutes. Reuse unchanged wire values, including seconds and coordinate precision.
export function editBody(form: TripFormValue, baseline: TripFormValue, input: Trip["input"],
  fixedStops: Set<string>): Schemas["TripInput"] {
  const body = toBody(form);
  const equal = (first: unknown, second: unknown) => JSON.stringify(first) === JSON.stringify(second);
  const sameStartZone = form.stops[0].timeZoneId === baseline.stops[0].timeZoneId;
  const sameEndZone = form.stops.at(-1)?.timeZoneId === baseline.stops.at(-1)?.timeZoneId;
  if (sameStartZone && form.departure === baseline.departure) body.departure = input.departure;
  if (sameEndZone && form.latestEnd === baseline.latestEnd) body.latestEnd = input.latestEnd;
  body.unavailable = body.unavailable.map((rest, index) => {
    const oldIndex = baseline.unavailable.findIndex(old => old.key === form.unavailable[index].key);
    return sameStartZone && equal(form.unavailable[index], baseline.unavailable[oldIndex]) ? input.unavailable[oldIndex] : rest;
  });
  body.stops = body.stops.map((stop, index) => {
    const oldIndex = baseline.stops.findIndex(old => old.key === form.stops[index].key);
    if (oldIndex < 0) return { ...stop, visit: { ...stop.visit, window: form.stops[index].windowed
      ? stop.visit.window : { start: body.departure, end: body.latestEnd } } };
    const old = input.stops[oldIndex];
    if (stop.id && fixedStops.has(stop.id)) return old;
    const value = form.stops[index];
    const before = baseline.stops[oldIndex];
    return { ...stop, visit: {
      place: equal(toPlace(value), toPlace(before)) ? old.visit.place : stop.visit.place,
      window: !value.windowed ? { start: body.departure, end: body.latestEnd }
        : value.timeZoneId === before.timeZoneId && value.windowed === before.windowed &&
          value.start === before.start && value.end === before.end ? old.visit.window : stop.visit.window,
      serviceSeconds: value.serviceMinutes === before.serviceMinutes ? old.visit.serviceSeconds : stop.visit.serviceSeconds,
    } };
  });
  if (form.extraMinutes === baseline.extraMinutes) body.maxExtraSeconds = input.maxExtraSeconds;
  if (form.frozenMinutes === baseline.frozenMinutes) body.frozenHorizonSeconds = input.frozenHorizonSeconds;
  if (form.finishMode === baseline.finishMode) body.finishMode = input.finishMode;
  if (form.maxFinishDistanceKm === baseline.maxFinishDistanceKm) body.maxFinishDistanceKm = input.maxFinishDistanceKm;
  if (input.costs && body.costs) {
    for (const name of costNames) {
      if (form.costs[name] === baseline.costs[name]) body.costs[name] = input.costs[name];
    }
  } else if (equal(form.costs, baseline.costs)) body.costs = input.costs;
  return body;
}
