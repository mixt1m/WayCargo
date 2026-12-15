import type { Vehicle } from "../src/features/fleet/vehicle-model";
import type { Trip } from "../src/features/trips/trip-model";

export const uuid = (tail: string) => `019b0000-0000-7000-8000-0000000000${tail}`;
export const id = uuid("e1");
export const vehicle: Vehicle = {
  id: uuid("d1"), version: "2", driverId: uuid("01"), active: true, bodyKind: "Box",
  interior: { lengthMm: 5000, widthMm: 2000, heightMm: 2000 }, door: { leftMm: 0, bottomMm: 0, widthMm: 2000, heightMm: 2000 },
  exterior: { lengthMm: 8500, widthMm: 2550, heightMm: 3600 }, maxPayloadKg: "5000.000", maxGrossKg: "12000.000", tareKg: "6500.000",
  supports: [], operatingRange: null, tags: [],
};
export const places = {
  Moscow: { location: { latitude: 55.75, longitude: 37.62 }, displayAddress: "Москва, Складская улица, 1", timeZoneId: "Europe/Moscow" },
  Vladimir: { location: { latitude: 56.13, longitude: 40.41 }, displayAddress: "Владимир, стоянка", timeZoneId: "Europe/Moscow" },
  Samara: { location: { latitude: 53.2, longitude: 50.15 }, displayAddress: "Самара, Заводское шоссе, 5", timeZoneId: "Europe/Samara" },
};
export const departure = "2027-03-01T06:00:00Z";
export const latestEnd = "2027-03-02T16:00:00Z";
const whole = { start: departure, end: latestEnd };
export const draft: Trip = {
  id, version: "1", driverId: uuid("01"), vehicleId: vehicle.id, state: "Draft", vehicleVersion: null, plan: null, packing: null, commitments: [],
  onboard: [], base: null, finishedEarly: false, input: {
    vehicleId: vehicle.id, departure, latestEnd, searchRadiusKm: 25, maxExtraMeters: "50500", maxExtraSeconds: "7200", frozenHorizonSeconds: "1800",
    unavailable: [{ start: "2027-03-01T19:00:00Z", end: "2027-03-02T03:00:00Z" }],
    costs: { litersPer100Km: "31.50", rubPerLiter: null, operatingRubPerKm: null, drivingRubPerHour: null, serviceWaitRubPerHour: null },
    stops: [
      { id: uuid("a1"), kind: "Start", visit: { place: places.Moscow, window: whole, serviceSeconds: "0" } },
      { id: uuid("a2"), kind: "Break", visit: { place: places.Vladimir, window: { start: "2027-03-01T09:00:00Z", end: "2027-03-01T12:00:00Z" }, serviceSeconds: "2700" } },
      { id: uuid("a3"), kind: "End", visit: { place: places.Samara, window: whole, serviceSeconds: "0" } },
    ],
  },
};
const times = [[departure, departure], ["2027-03-01T09:10:00Z", "2027-03-01T09:55:00Z"], ["2027-03-02T07:00:00Z", "2027-03-02T07:00:00Z"]];
export const planned = (completed = 0): Trip => ({
  ...draft, version: String(2 + completed), state: "Planned", vehicleVersion: "2", plan: {
    version: "1",
    stops: draft.input.stops.map((stop, index) => ({
      arrival: times[index][0], departure: times[index][1],
      stop: { ...stop, id: stop.id!, state: index < completed ? "Completed" : "Pending", cargoId: null, orderId: null, actualAt: index < completed ? times[index][1] : null },
    })),
    capacity: [{ fromStopId: uuid("a1"), toStopId: uuid("a2"), remainingKg: "5000.000", remainingM3: "20.000" },
      { fromStopId: uuid("a2"), toStopId: uuid("a3"), remainingKg: "2000.000", remainingM3: "2.000" }],
    route: {
      lines: [[places.Moscow.location, { latitude: 55.9, longitude: 39 }, places.Vladimir.location], [places.Vladimir.location, places.Samara.location]],
      legs: [{ distanceMeters: "190000", drivingSeconds: "11400" }, { distanceMeters: "880500", drivingSeconds: "50400" }],
      total: { distanceMeters: "1070500", drivingSeconds: "61800" }, territory: "Unknown", hasFerry: false, hasToll: true, knownTollCost: null,
      providerRevision: "test", dataset: null, warnings: ["TruckLengthAndWidthNotVerified"],
    },
  },
});
