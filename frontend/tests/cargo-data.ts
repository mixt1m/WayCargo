import type { CargoDetails } from "../src/features/cargo/cargo-model";
import { places, uuid } from "./trip-data";

export const cargoId = uuid("c1");
const window = { start: "2027-03-01T10:00:00Z", end: "2027-03-01T15:00:00Z" };
const visit = (locality: string, place: CargoDetails["pickup"]["place"]) => ({ place, locality, window, serviceSeconds: "1800" });
export const cargo: CargoDetails = {
  id: cargoId, version: "2", state: "Published", title: "Оборудование в ящиках", description: null, price: { amount: "48000.00", currency: "RUB" },
  pickup: visit("Ногинск", places.Moscow), delivery: visit("Тольятти", places.Samara), groups: [], pieceCount: 4,
  totalMassKg: "800.000", totalVolumeM3: "3.200", expiresAt: "2027-03-01T10:00:00Z", assignedOrderId: null,
  createdAt: "2027-02-01T10:00:00Z", publishedAt: "2027-02-01T10:00:00Z",
};
