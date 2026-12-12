import type { components } from "@/api/generated/waycargo-v1";
import { decimal, normalize } from "./decimal-input";
import { defaultTimeZone } from "./time-zones";

export type Point = components["schemas"]["Point"];
type Place = components["schemas"]["Place"];

export type PlaceForm = { address: string; latitude: string; longitude: string; timeZoneId: string };

export const MAX_ADDRESS = 300;
export const emptyPlace: PlaceForm = { address: "", latitude: "", longitude: "", timeZoneId: defaultTimeZone };

export const toPlaceForm = ({ displayAddress, location, timeZoneId }: Place): PlaceForm =>
  ({ address: displayAddress, latitude: String(location.latitude), longitude: String(location.longitude), timeZoneId });

export function placePoint({ latitude, longitude }: PlaceForm): Point | undefined {
  const [lat, lon] = [decimal(latitude, 20, -90, 90), decimal(longitude, 20, -180, 180)];
  return lat && lon ? { latitude: Number(lat), longitude: Number(lon) } : undefined;
}

export function placeError(place: PlaceForm): string | undefined {
  if (!place.address.trim() || place.address.length > MAX_ADDRESS) return "Укажите полный адрес.";
  return placePoint(place) ? undefined : "Выберите адрес из списка, на карте или укажите координаты.";
}

// Expects a place without errors.
export const toPlace = (place: PlaceForm): Place => ({
  displayAddress: place.address.trim(), timeZoneId: place.timeZoneId,
  location: { latitude: Number(normalize(place.latitude)), longitude: Number(normalize(place.longitude)) },
});
