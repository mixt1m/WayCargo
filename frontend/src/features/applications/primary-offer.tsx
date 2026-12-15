import { formatDateTime, formatWindow } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import type { Application } from "./application-model";

export function PrimaryOffer({ offer }: { offer: NonNullable<Application["primary"]> }) {
  return <>
    <small>Основной груз · автомобиль № {offer.vehicleId.slice(-8)}</small>
    <small>Выезд {formatDateTime(offer.departure, defaultTimeZone)} МСК</small>
    <small>Предельный срок {formatDateTime(offer.latestEnd, defaultTimeZone)} МСК</small>
    <small>Погрузка и выгрузка по плану {formatWindow({
      start: offer.pickupArrival, end: offer.deliveryDeparture,
    }, defaultTimeZone)} МСК</small>
  </>;
}
