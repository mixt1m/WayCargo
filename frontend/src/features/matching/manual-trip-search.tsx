"use client";

import Link from "next/link";
import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from "react";
import { errorCode } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { FormField, Select } from "@/components/ui/fields";
import { Button, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleTitle } from "@/features/fleet/vehicle-model";
import { loadOpenTrips, loadTrip, tripFailure } from "@/features/trips/trip-api";
import { tripStates } from "@/features/trips/trip-model";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { calculateManual } from "./matching-api";
import { manualReasons } from "./matching-model";
import { RecommendationDetails } from "./trip-search";

async function loadChoices(signal: AbortSignal) {
  const trips = await loadOpenTrips(signal);
  const vehicles = trips.length ? await loadVehicles(signal) : [];
  return { trips, vehicles };
}

export function ManualTripSearch({ cargoId, onBack }: { cargoId: string; onBack: () => void }) {
  const fieldId = useId();
  const { data, failure, reload } = useResource(loadChoices);
  const commandKey = useCommandKey();
  const request = useRef<AbortController | null>(null);
  const [selected, setSelected] = useState("");
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string>();
  const [result, setResult] = useState<string>();
  const [applied, setApplied] = useState<string>();
  const [revision, setRevision] = useState(0);
  const trip = data?.trips.find(item => item.id === selected);
  const vehicle = data?.vehicles.find(item => item.id === trip?.vehicleId);
  const tripId = result ? selected : undefined;
  const { data: loaded } = useResource(useCallback((signal: AbortSignal) =>
    tripId ? loadTrip(tripId, signal) : Promise.resolve(undefined), [tripId]), 15_000);
  useEffect(() => () => request.current?.abort(), []);

  async function check(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!selected || request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setProblem(undefined);
    setResult(undefined);
    try {
      const id = await calculateManual(selected, cargoId, commandKey({ selected, cargoId, revision }), controller.signal);
      if (!controller.signal.aborted) {
        setResult(id);
        setRevision(value => value + 1);
      }
    } catch (error) {
      if (!controller.signal.aborted) {
        setProblem(tripFailure(error, manualReasons));
        if (["Expired", "StaleVersion", "StateConflict"].includes(errorCode(error) ?? "")) setRevision(value => value + 1);
      }
    } finally {
      request.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return <div className="stack">
    <div><Button variant="secondary" onClick={onBack}>Назад к грузу</Button></div>
    {failure ? <ErrorState title="Рейсы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState>
      : !data ? <Spinner />
      : !data.trips.length ? <EmptyState title="Нет рейсов для подбора">
        <p>Для перевозки нужен запланированный рейс или рейс в пути.</p>
        <Link className="button primary" href="/carrier/trips/new">Создать рейс</Link>
      </EmptyState>
      : <form className="form" onSubmit={check}>
        <FormField id={fieldId} label="Рейс">
          {props => <Select {...props} value={selected} disabled={busy} onChange={event => {
            setSelected(event.target.value);
            setProblem(undefined);
            setResult(undefined);
            setApplied(undefined);
          }}>
            <option value="">Выберите рейс</option>
            {data.trips.map(item => <option key={item.id} value={item.id}>
              {formatDateTime(item.departure, defaultTimeZone)} МСК · {tripStates[item.state].label} · {item.origin} — {item.destination}
            </option>)}
          </Select>}
        </FormField>
        {trip && <p>Автомобиль: {vehicle && `${vehicleTitle(vehicle)} · `}№ {trip.vehicleId.slice(-8)}</p>}
        <div><Button type="submit" disabled={!selected || !!applied} loading={busy}>
          {result ? "Проверить заново" : "Проверить перевозку"}</Button></div>
        {busy && <Spinner label="Проверяем возможность перевозки…" />}
        {problem && <p className="notice tone-danger" role="alert">{problem}</p>}
      </form>}
    {result && <RecommendationDetails key={result} id={result} trip={loaded?.trip} applied={applied} onApplied={setApplied} />}
  </div>;
}
