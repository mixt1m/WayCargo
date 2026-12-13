"use client";

import { useCallback } from "react";
import { useResource } from "@/api/use-resource";
import { Dialog } from "@/components/ui/interactive";
import { Button, ErrorState, Spinner } from "@/components/ui/primitives";
import { ReviewList } from "@/features/reviews/review-list";
import { formatCelsius, formatDecimal, formatDuration, formatRubles, formatWindow } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";
import { loadPublishedDetails, type PublishedDetails } from "./matching-api";

export function PublishedCargoDetails({ id, onManual, onPrimary }: {
  id: string; onManual: () => void; onPrimary: (deliveryZone: string) => void;
}) {
  const { data, failure, reload } = useResource(
    useCallback((signal: AbortSignal) => loadPublishedDetails(id, signal), [id]), 15_000);
  if (failure) return <ErrorState title="Подробности груза недоступны"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState>;
  if (!data) return <Spinner />;
  return <div className="stack">
    <PublishedCargoContent data={data} />
    <div className="form-actions">
      <Button onClick={() => onPrimary(data.delivery.timeZoneId)}>Рассчитать перевозку</Button>
      <Button variant="secondary" onClick={onManual}>Подобрать к существующему рейсу</Button>
    </div>
  </div>;
}

export function PublishedCargoContent({ data }: { data: PublishedDetails }) {
  const { cargo, pickup, delivery, shipperDisplayName, shipperReputation } = data;
  return <div className="stack published-cargo-details">
    <h3>{cargo.title}</h3>
    {cargo.description && <p>{cargo.description}</p>}
    <dl className="details">
      <div><dt>Отправитель</dt><dd>{shipperDisplayName ?? "Имя не указано"}
        <div className="text-small">
          {shipperReputation.average === null ? <span className="muted">Нет отзывов</span>
            : <>{formatDecimal(Number(shipperReputation.average).toFixed(1))} из 5 · отзывов: {formatDecimal(shipperReputation.count)}{" "}
              <Dialog trigger={<button type="button" className="link-button">Смотреть отзывы</button>}
                title="Отзывы об отправителе" description="Отзывы перевозчиков после закрытия заказов.">
                <ReviewList cargoId={cargo.id} />
              </Dialog></>}
        </div>
      </dd></div>
      <div><dt>Цена</dt><dd>{formatRubles(cargo.price)}</dd></div>
      <div><dt>Мест</dt><dd>{cargo.pieceCount} шт. · {formatDecimal(cargo.totalMassKg)} кг · {formatDecimal(cargo.totalVolumeM3)} м³</dd></div>
    </dl>
    <ol className="timeline">
      <Stop title="Погрузка" place={pickup} area={cargo.pickup} />
      <Stop title="Выгрузка" place={delivery} area={cargo.delivery} />
    </ol>
    {cargo.groups.length > 0 && <details className="more">
      <summary>Характеристики мест</summary>
      <ul className="route-notes">{cargo.groups.map((group, index) => {
        const { size, requiredTemperature } = group;
        const dimensions = size ? `${size.lengthMm} × ${size.widthMm} × ${size.heightMm} мм` : `${formatDecimal(group.volumeM3)} м³`;
        const conditions = [
          group.allowedOrientations.length < 6 && "ограничена ориентация",
          group.stackable ? `сверху до ${formatDecimal(group.maxTopMassKg ?? "0")} кг` : "ничего не ставить сверху",
          requiredTemperature && `от ${formatCelsius(requiredTemperature.minCelsius)} до ${formatCelsius(requiredTemperature.maxCelsius)} °C`,
          ...group.tags,
          !group.constraintsKnown && "есть особые условия",
        ].filter(Boolean);
        return <li key={index}>{group.quantity} шт. · {dimensions} · {formatDecimal(group.massKg)} кг за место
          <p className="muted text-small">{conditions.join(" · ")}</p></li>;
      })}</ul>
    </details>}
  </div>;
}

function Stop({ title, place, area }: { title: string; place: PublishedDetails["pickup"]; area: PublishedDetails["cargo"]["pickup"] }) {
  return <li><small>{title} · {formatDuration(area.serviceSeconds)}</small><strong>{place.displayAddress}</strong>
    <p>{formatWindow(area.window, place.timeZoneId)} <span className="muted">· {timeZoneLabel(place.timeZoneId)}</span></p>
  </li>;
}
