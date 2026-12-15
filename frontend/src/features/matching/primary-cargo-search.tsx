"use client";

import Link from "next/link";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { errorCode, fieldErrors } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { AddressField } from "@/components/map/address-field";
import { Button, Card, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleTitle, type Vehicle } from "@/features/fleet/vehicle-model";
import { CostFields, RestFields, TripDateField, VehicleField } from "@/features/trips/journey-fields";
import { tripFailure } from "@/features/trips/trip-api";
import { SearchSettingsFields } from "@/features/trips/search-settings-fields";
import { defaultSearchSettings, emptyJourney, journeyBody, searchSettingsBody, validateJourney, validateSearchSettings, type SearchFormValue } from "@/features/trips/trip-model";
import { emptyPlace, placeError, toPlace } from "@/lib/place";
import { useFormErrors } from "@/lib/use-form-errors";
import { calculatePrimary, type PrimaryCargoReceipt } from "./matching-api";
import { primaryReasons } from "./matching-model";
import { PrimaryCargoResult } from "./primary-cargo-result";

async function loadActiveVehicles(signal: AbortSignal) {
  return (await loadVehicles(signal)).filter(vehicle => vehicle.active);
}

export function PrimaryCargoSearch({ cargoId, deliveryZone, onBack }: {
  cargoId: string; deliveryZone: string; onBack: () => void;
}) {
  const { data: vehicles, failure, reload } = useResource(loadActiveVehicles);
  return <div className="stack">
    <div><Button variant="secondary" onClick={onBack}>Назад к грузу</Button></div>
    <h3>Расчёт перевозки основного груза</h3>
    {failure ? <ErrorState title="Автомобили не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState>
      : !vehicles ? <Spinner />
      : !vehicles.length ? <EmptyState title="Нужен активный автомобиль">
        <Link className="button primary" href="/carrier/fleet">К автомобилям</Link>
      </EmptyState>
      : <PrimaryCargoForm cargoId={cargoId} vehicles={vehicles} deliveryZone={deliveryZone} />}
  </div>;
}

function PrimaryCargoForm({ cargoId, vehicles, deliveryZone }: {
  cargoId: string; vehicles: Vehicle[]; deliveryZone: string;
}) {
  const [form, setForm] = useState(() => ({
    ...emptyJourney(vehicles.length === 1 ? vehicles[0].id : ""), ...defaultSearchSettings,
    finishMode: "Flexible" as SearchFormValue["finishMode"], origin: emptyPlace,
  }));
  const zone = form.origin.timeZoneId;
  const vehicle = vehicles.find(item => item.id === form.vehicleId);
  const { formRef, errors, check, reject } = useFormErrors(form, value => {
    const errors = { ...validateJourney(value, value.origin.timeZoneId, deliveryZone), ...validateSearchSettings(value) };
    const addressError = placeError(value.origin);
    if (addressError) errors["origin.place.displayAddress"] = addressError;
    return errors;
  });
  const commandKey = useCommandKey();
  const request = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string>();
  const [receipt, setReceipt] = useState<PrimaryCargoReceipt>();
  const [applied, setApplied] = useState(false);
  const revision = useRef(0);
  useEffect(() => () => request.current?.abort(), []);

  function change(values: Partial<typeof form>) {
    setForm(current => ({ ...current, ...values }));
    setProblem(undefined);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (request.current || !check()) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setProblem(undefined);
    try {
      const body = { ...journeyBody(form, zone, deliveryZone), origin: toPlace(form.origin), cargoId,
        searchSettings: searchSettingsBody(form) };
      const result = await calculatePrimary(body, commandKey({ body, revision: revision.current }), controller.signal);
      if (!controller.signal.aborted) setReceipt(result);
    } catch (error) {
      if (!controller.signal.aborted) {
        const code = errorCode(error);
        if (code === "Expired" || code === "StaleVersion" || code === "StateConflict") revision.current++;
        const fields = fieldErrors(error).map(field => [field === "origin.displayAddress" ? "origin.place.displayAddress" : field,
          "Сервер не принял это значение."]);
        if (fields.length) reject(Object.fromEntries(fields));
        setProblem(tripFailure(error, primaryReasons));
      }
    } finally {
      if (request.current === controller) {
        request.current = null;
        if (!controller.signal.aborted) setBusy(false);
      }
    }
  }

  if (applied) return <p className="notice tone-success" role="status">Отклик отправлен. Следите за ответом отправителя
    в разделе <Link href="/carrier/applications">«Мои отклики»</Link>.</p>;
  if (receipt) return <PrimaryCargoResult key={receipt.id} receipt={receipt} vehicle={vehicle ? vehicleTitle(vehicle) : "Выбранный автомобиль"}
    onApplied={() => setApplied(true)} onRecalculate={() => { revision.current++; setReceipt(undefined); }} />;

  return <form ref={formRef} className="stack" onSubmit={submit} noValidate>
    <fieldset className="form" disabled={busy}>
      <VehicleField vehicles={vehicles} value={form.vehicleId} error={errors.vehicleId}
        onChange={vehicleId => change({ vehicleId })} />
      <Card className="panel form">
        <h3>Начальная точка и время</h3>
        <AddressField path="origin" value={form.origin} error={errors["origin.place.displayAddress"]} onChange={origin => {
          setForm(current => ({ ...current, origin: { ...current.origin, ...origin } }));
          setProblem(undefined);
        }} />
        <TripDateField name="departure" label="Выезд" zone={zone} value={form.departure}
          error={errors.departure} onChange={departure => change({ departure })} />
        <TripDateField name="latestEnd" label="Закончить не позже" zone={deliveryZone} value={form.latestEnd}
          error={errors.latestEnd} onChange={latestEnd => change({ latestEnd })} />
      </Card>
      <RestFields zone={zone} unavailable={form.unavailable} errors={errors}
        onChange={unavailable => change({ unavailable })} />
      <SearchSettingsFields value={form} errors={errors} onChange={change} />
      <CostFields costs={form.costs} errors={errors} onChange={costs => change({ costs })} />
    </fieldset>
    <div className="form-actions">
      <Button type="submit" loading={busy}>{problem ? "Повторить расчёт" : "Рассчитать перевозку"}</Button>
      {busy && <Button variant="secondary" onClick={() => {
        request.current?.abort();
        request.current = null;
        setBusy(false);
      }}>Отменить запрос</Button>}
    </div>
    {busy && <Spinner label="Проверяем маршрут, расписание и укладку…" />}
    {problem && <p className="notice tone-danger" role="alert">{problem}</p>}
  </form>;
}
