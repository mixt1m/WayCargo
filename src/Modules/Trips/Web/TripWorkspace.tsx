import { useEffect, useState } from "react";
import type { FormEvent } from "react";
import type { FleetApi, Vehicle } from "../../Fleet/Web/fleet-api";
import { AddressPicker } from "../../Routing/Web/AddressPicker";
import { MatchingPanel } from "../../Matching/Web/MatchingPanel";
import { RoutingMap } from "../../Routing/Web/RoutingMap";
import type { Point, RoutingApi } from "../../Routing/Web/routing-api";
import { TripProblem } from "./trip-api";
import type { CostProfile, Place, StopInput, StopKind, Trip, TripApi, TripInput, TripListItem, TripState } from "./trip-api";

type Props = { api: TripApi; fleet: FleetApi; routing: RoutingApi; tileKey: string; center: Point };
const states: Record<TripState, string> = {
  Draft: "Черновик", Planned: "Запланирован", Active: "В пути", Completed: "Завершён", Cancelled: "Отменён",
};
const kinds: Record<StopKind, string> = {
  Start: "Старт", End: "Финиш", Waypoint: "Промежуточная точка", Break: "Отдых",
  Pickup: "Погрузка", Delivery: "Разгрузка",
};
const costLabels: Record<keyof CostProfile, string> = {
  litersPer100Km: "Расход топлива, л/100 км", rubPerLiter: "Топливо, ₽/л", operatingRubPerKm: "Эксплуатация, ₽/км",
  drivingRubPerHour: "Вождение, ₽/ч", serviceWaitRubPerHour: "Ожидание и обслуживание, ₽/ч",
};
const errors: Record<string, string> = {
  Unauthorized: "Войдите в систему.", Forbidden: "Проверьте роль перевозчика и допуск водителя и машины.",
  NotFound: "Рейс или машина недоступны.", InvalidInput: "Проверьте даты, адреса и длительности.",
  NoRoute: "Маршрут не укладывается в заданные окна и интервалы отдыха.",
  UnsupportedProfile: "Поставщик не поддерживает параметры этой машины.",
  StateConflict: "Операция недоступна. Проверьте состояние рейса и занятость машины.",
  PreconditionFailed: "Рейс изменился. Откройте его заново.", StaleVersion: "Машина или рейс изменились. Обновите данные.",
  QuotaExceeded: "Достигнут лимит маршрутизации. Повторите позже.",
};

function message(error: unknown) {
  return error instanceof TripProblem && error.code && errors[error.code]
    ? errors[error.code] : "Операция недоступна. Повторите запрос позже.";
}
function utc(text: string) {
  return text ? new Date(`${text}Z`).toISOString() : "";
}
function date(value: string) {
  return new Date(value).toLocaleString("ru-RU", { timeZone: "UTC" });
}
function minutes(seconds: string) {
  return Number(seconds) / 60;
}

export function TripWorkspace({ api, fleet, routing, tileKey, center }: Props) {
  const [items, setItems] = useState<TripListItem[]>([]);
  const [cursor, setCursor] = useState<string | null>(null);
  const [vehicles, setVehicles] = useState<Vehicle[]>([]);
  const [vehicleCursor, setVehicleCursor] = useState<string | null>(null);
  const [selected, setSelected] = useState<Trip>();
  const [editing, setEditing] = useState(false);
  const [position, setPosition] = useState<Point>();
  const [setPositionVisible, showPosition] = useState(false);
  const [status, setStatus] = useState("");
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let current = true;
    void api.list().then(page => {
      if (current) { setItems(page.items); setCursor(page.nextCursor); }
    }).catch(error => { if (current) setStatus(message(error)); });
    void fleet.list().then(page => {
      if (current) { setVehicles(page.items); setVehicleCursor(page.nextCursor); }
    }).catch(error => { if (current) setStatus(message(error)); });
    return () => { current = false; };
  }, [api, fleet]);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setStatus("");
    try { await action(); } catch (error) { setStatus(message(error)); } finally { setBusy(false); }
  }

  function display(trip: Trip) {
    setSelected(trip);
    setEditing(false);
    setPosition(undefined);
    showPosition(false);
  }

  function update(trip: Trip) {
    display(trip);
    const item: TripListItem = { id: trip.id, vehicleId: trip.vehicleId, version: trip.version, state: trip.state,
      departure: trip.input.departure, latestEnd: trip.input.latestEnd,
      origin: trip.input.stops[0].visit.place.displayAddress,
      destination: trip.input.stops[trip.input.stops.length - 1].visit.place.displayAddress };
    setItems(old => old.some(item => item.id === trip.id)
      ? old.map(existing => existing.id === item.id ? item : existing) : [item, ...old]);
  }

  const pending = selected?.plan?.stops.find(item => item.stop.state !== "Completed");
  const plan = selected?.plan;

  return <section aria-label="Рейсы перевозчика">
    <h1>Мои рейсы</h1>
    <p role="status">{status}</p>
    <button disabled={busy} onClick={() => { setSelected(undefined); setEditing(true); }}>Новый рейс</button>
    <ul>{items.map(trip => <li key={trip.id}>
      <button disabled={busy} onClick={() => void run(async () => display(await api.get(trip.id)))}>
        {trip.origin} → {trip.destination}{" · "}{states[trip.state]}{" · "}{date(trip.departure)} UTC
      </button>
    </li>)}</ul>
    {cursor && <button disabled={busy} onClick={() => void run(async () => {
      const page = await api.list(cursor);
      setItems(old => [...old, ...page.items.filter(item => old.every(existing => existing.id !== item.id))]);
      setCursor(page.nextCursor);
    })}>Ещё рейсы</button>}
    {editing && <>
      {vehicleCursor && <button disabled={busy} onClick={() => void run(async () => {
        const page = await fleet.list(vehicleCursor);
        setVehicles(old => [...old, ...page.items]); setVehicleCursor(page.nextCursor);
      })}>Загрузить ещё машины</button>}
      <TripForm key={selected?.id ?? "new"} trip={selected} vehicles={vehicles} busy={busy} routing={routing}
        tileKey={tileKey} center={center} onCancel={() => setEditing(false)} onSave={input =>
          void run(async () => update(selected ? await api.edit(selected, input) : await api.create(input)))} />
    </>}
    {selected && !editing && <article>
      <h2>{states[selected.state]}</h2>
      <p>Отправление {date(selected.input.departure)} UTC · Срок {date(selected.input.latestEnd)} UTC</p>
      {(["Draft", "Planned"] as TripState[]).includes(selected.state) && selected.commitments.length === 0 &&
        <button disabled={busy} onClick={() => setEditing(true)}>Редактировать</button>}
      {selected.state === "Draft" && transition("plan", "Построить маршрут")}
      {selected.state === "Planned" && transition("activate", "Начать рейс")}
      {selected.state === "Planned" && transition("replan", "Пересчитать маршрут")}
      {(["Draft", "Planned"] as TripState[]).includes(selected.state) && selected.commitments.length === 0 &&
        transition("cancel", "Отменить рейс")}
      {selected.state === "Active" && pending && !pending.stop.orderId &&
        <button disabled={busy} onClick={() => void run(async () => update(await api.complete(selected, pending.stop.id)))}>
          Завершить остановку «{kinds[pending.stop.kind]}»
        </button>}
      {selected.state === "Active" && !pending && transition("finish", "Завершить рейс")}
      {selected.state === "Active" && pending && <button disabled={busy}
        onClick={() => showPosition(value => !value)}>Указать текущее положение</button>}
      {selected.state === "Active" && setPositionVisible && <div>
        <RoutingMap tileKey={tileKey} center={selected.base?.location ?? center} pin={position} onPin={setPosition} />
        <button disabled={busy || !position} onClick={() => position && void run(async () =>
          update(await api.transition(selected, "replan", { location: position, at: new Date().toISOString() })))}>
          Подтвердить положение и пересчитать маршрут
        </button>
      </div>}
      {plan && <>
        {(selected.state === "Active" || selected.state === "Planned") &&
          <MatchingPanel key={selected.id + selected.version} tripId={selected.id} api={api.matching} tileKey={tileKey}
            center={selected.input.stops[0].visit.place.location} baseline={{ type: "MultiLineString",
              coordinates: plan.route.lines.map(line => line.map(p => [p.longitude,p.latitude])) }} />}
        <p>План {plan.version} · {(Number(plan.route.total.distanceMeters) / 1000).toLocaleString("ru-RU")} км ·
          {" "}{minutes(plan.route.total.drivingSeconds).toLocaleString("ru-RU")} мин в пути</p>
        <RoutingMap tileKey={tileKey} center={selected.input.stops[0].visit.place.location}
          stops={plan.stops.map(item => item.stop.visit.place.location)} baseline={{ type: "MultiLineString",
            coordinates: plan.route.lines.map(line => line.map(point => [point.longitude, point.latitude])) }} />
        {plan.route.territory !== "DomesticConfirmed" && <p role="status">{plan.route.territory === "ForeignDetected"
          ? "В маршруте обнаружен иностранный транзит." : "Маршрут целиком по РФ не подтверждён."}</p>}
        {plan.route.hasFerry && <p>В маршруте есть паром.</p>}
        {plan.route.hasToll === true && <p>В маршруте есть платные участки.</p>}
        {plan.route.warnings.includes("TruckLengthAndWidthNotVerified") &&
          <p>Поставщик не подтвердил ограничения по длине и ширине машины.</p>}
        <ol>{plan.stops.map(({ stop, arrival, departure }, index) => <li key={stop.id}>
          {kinds[stop.kind]} · {stop.visit.place.displayAddress} · {date(arrival)} – {date(departure)} UTC
          {stop.actualAt && ` · Выполнено ${date(stop.actualAt)} UTC`}
          {plan.capacity[index] && ` · На следующем участке свободно ${plan.capacity[index].remainingKg} кг,
            ${plan.capacity[index].remainingM3} м³`}
        </li>)}</ol>
      </>}
    </article>}
  </section>;

  function transition(action: "plan" | "activate" | "replan" | "finish" | "cancel", label: string) {
    const trip = selected!;
    return <button disabled={busy} onClick={() => void run(async () =>
      update(await api.transition(trip, action)))}>{label}</button>;
  }
}

type FormProps = Pick<Props, "routing" | "tileKey" | "center"> & {
  trip?: Trip; vehicles: Vehicle[]; busy: boolean; onSave: (input: TripInput) => void; onCancel: () => void;
};
type FormStop = { key: string; id: string | null; kind: StopKind; place?: Place; start: string; end: string; minutes: string };
const emptyStop = (kind: StopKind): FormStop => ({
  key: crypto.randomUUID(), id: null, kind, start: "", end: "", minutes: kind === "Break" ? "30" : "0",
});

function TripForm({ trip, vehicles, routing, tileKey, center, busy, onSave, onCancel }: FormProps) {
  const input = trip?.input;
  const [vehicleId, setVehicle] = useState(input?.vehicleId ?? "");
  const [departure, setDeparture] = useState(input?.departure.slice(0, 23) ?? "");
  const [deadline, setDeadline] = useState(input?.latestEnd.slice(0, 23) ?? "");
  const [stops, setStops] = useState<FormStop[]>(() => input?.stops.map(stop => ({
    key: stop.id ?? crypto.randomUUID(), id: stop.id, kind: stop.kind, place: stop.visit.place,
    start: stop.visit.window.start.slice(0, 23), end: stop.visit.window.end.slice(0, 23),
    minutes: String(minutes(stop.visit.serviceSeconds)),
  })) ?? [emptyStop("Start"), emptyStop("End")]);
  const [unavailable, setUnavailable] = useState(() => input?.unavailable.map(window =>
    ({ key: crypto.randomUUID(), start: window.start.slice(0, 23), end: window.end.slice(0, 23) })) ?? []);
  const [costs, setCosts] = useState<CostProfile>(input?.costs ?? {
    litersPer100Km: null, rubPerLiter: null, operatingRubPerKm: null, drivingRubPerHour: null, serviceWaitRubPerHour: null,
  });
  const [extraMeters, setExtraMeters] = useState(input?.maxExtraMeters ?? "50000");
  const [extraSeconds, setExtraSeconds] = useState(input?.maxExtraSeconds ?? "7200");
  const [horizon, setHorizon] = useState(input?.frozenHorizonSeconds ?? "1800");

  function patch(index: number, changes: Partial<FormStop>) {
    setStops(old => old.map((stop, i) => i === index ? { ...stop, ...changes } : stop));
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    if (stops.some(stop => !stop.place)) return;
    const plannedStops: StopInput[] = stops.map(stop => ({ id: stop.id, kind: stop.kind, visit: {
      place: stop.place!, window: { start: utc(stop.start || departure), end: utc(stop.end || deadline) },
      serviceSeconds: String(Math.round(Number(stop.minutes) * 60)),
    } }));
    onSave({ vehicleId, departure: utc(departure), latestEnd: utc(deadline), stops: plannedStops,
      unavailable: unavailable.map(window => ({ start: utc(window.start), end: utc(window.end) })),
      costs, maxExtraMeters: extraMeters, maxExtraSeconds: extraSeconds, frozenHorizonSeconds: horizon });
  }

  return <form onSubmit={submit}>
    <fieldset disabled={busy}>
      <legend>{trip ? "Редактирование рейса" : "Новый рейс"}</legend>
      <label>Машина <select value={vehicleId} required onChange={event => setVehicle(event.target.value)}>
        <option value="">Выберите машину</option>
        {!vehicles.some(vehicle => vehicle.id === vehicleId) && vehicleId && <option value={vehicleId}>{vehicleId}</option>}
        {vehicles.filter(vehicle => vehicle.active).map(vehicle => <option key={vehicle.id} value={vehicle.id}>
          {vehicle.bodyKind} · {vehicle.maxPayloadKg} кг · {vehicle.id.slice(-8)}
        </option>)}
      </select></label>
      <label>Отправление (UTC) <input required type="datetime-local" step="0.001" value={departure}
        onChange={event => setDeparture(event.target.value)} /></label>
      <label>Крайний срок (UTC) <input required type="datetime-local" step="0.001" value={deadline}
        onChange={event => setDeadline(event.target.value)} /></label>
      {stops.map((stop, index) => <fieldset key={stop.key}>
        <legend>{kinds[stop.kind]}</legend>
        {stop.place && <>
          <p>{stop.place.displayAddress}</p>
          <label>Часовой пояс (IANA) <input required value={stop.place.timeZoneId} onChange={event =>
            patch(index, { place: { ...stop.place!, timeZoneId: event.target.value } })} /></label>
        </>}
        <AddressPicker api={routing} tileKey={tileKey} center={stop.place?.location ?? center}
          onConfirm={candidate => patch(index, { place: {
            location: candidate.point, displayAddress: candidate.label, timeZoneId: candidate.timeZoneId ?? "UTC",
          } })} />
        <label>Начало окна (UTC) <input type="datetime-local" step="0.001" value={stop.start}
          onChange={event => patch(index, { start: event.target.value })} /></label>
        <label>Конец окна (UTC) <input type="datetime-local" step="0.001" value={stop.end}
          onChange={event => patch(index, { end: event.target.value })} /></label>
        <label>Длительность, мин <input required type="number" min={stop.kind === "Break" ? 1 : 0} max={10080}
          step="any" value={stop.minutes} onChange={event => patch(index, { minutes: event.target.value })} /></label>
        {index > 0 && index < stops.length - 1 && <button type="button"
          onClick={() => setStops(old => old.filter((_, i) => i !== index))}>Удалить остановку</button>}
        {index > 1 && index < stops.length - 1 && <button type="button" onClick={() => setStops(old => [
          ...old.slice(0, index - 1), old[index], old[index - 1], ...old.slice(index + 1),
        ])}>Переместить выше</button>}
      </fieldset>)}
      {(["Waypoint", "Break"] as const).map(kind => <button type="button" key={kind} disabled={stops.length >= 50}
        onClick={() => setStops(old => [...old.slice(0, -1), emptyStop(kind), old[old.length - 1]])}>
        Добавить {kind === "Break" ? "отдых" : "остановку"}
      </button>)}
      <fieldset><legend>Интервалы недоступности</legend>
        {unavailable.map((window, index) => <div key={window.key}>
          {(["start", "end"] as const).map(key => <label key={key}>{key === "start" ? "Начало UTC" : "Конец UTC"}
            <input required type="datetime-local" step="0.001" value={window[key]} onChange={event =>
              setUnavailable(old => old.map((item, i) => i === index ? { ...item, [key]: event.target.value } : item))}
            /></label>)}
          <button type="button" onClick={() => setUnavailable(old => old.filter((_, i) => i !== index))}>
            Удалить интервал
          </button>
        </div>)}
        <button type="button" disabled={unavailable.length >= 100} onClick={() =>
          setUnavailable(old => [...old, { key: crypto.randomUUID(), start: "", end: "" }])}>Добавить интервал</button>
      </fieldset>
      <fieldset><legend>Параметры подбора</legend>
        <label>Дополнительный путь, м <input required type="number" min={0} max={10000000} value={extraMeters}
          onChange={event => setExtraMeters(event.target.value)} /></label>
        <label>Дополнительное время, с <input required type="number" min={0} max={604800} value={extraSeconds}
          onChange={event => setExtraSeconds(event.target.value)} /></label>
        <label>Горизонт защиты, с <input required type="number" min={0} max={604800} value={horizon}
          onChange={event => setHorizon(event.target.value)} /></label>
        {(Object.keys(costLabels) as (keyof CostProfile)[]).map(key => <label key={key}>{costLabels[key]}
          <input type="number" min={0} step="0.01" value={costs[key] ?? ""}
            onChange={event => setCosts(old => ({ ...old, [key]: event.target.value || null }))} />
        </label>)}
      </fieldset>
      <button type="submit" disabled={stops.some(stop => !stop.place)}>Сохранить</button>
      <button type="button" onClick={onCancel}>Отмена</button>
    </fieldset>
  </form>;
}
