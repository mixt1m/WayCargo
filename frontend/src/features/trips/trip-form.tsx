"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent, type ReactNode } from "react";
import { ArrowDown, ArrowUp, Coffee, MapPin, Plus, Trash2 } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { AddressField } from "@/components/map/address-field";
import { Checkbox, FormField, Input, Select } from "@/components/ui/fields";
import { Button, Card, EmptyState, ErrorState, IconButton, Spinner } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleGaps, vehicleTitle, type Vehicle } from "@/features/fleet/vehicle-model";
import { timeZoneLabel } from "@/lib/time-zones";
import { useFormErrors, type FormErrors } from "@/lib/use-form-errors";
import { api } from "@/session/session";
import { loadTrip, tripFailure, type LoadedTrip } from "./trip-api";
import { SearchRadiusField } from "./search-radius-field";
import {
  costLabels, emptyRest, emptyStop, emptyTrip, isChangeable, MAX_STOPS, stopKinds, toBody, toForm, validateTrip,
  type RestForm, type StopForm, type TripFormValue,
} from "./trip-model";

export function TripEditor({ id }: { id?: string }) {
  const { data, failure, reload } = useResource(useCallback(async (signal: AbortSignal) => {
    const [vehicles, initial] = await Promise.all([loadVehicles(signal), id ? loadTrip(id, signal) : undefined]);
    return { vehicles: vehicles.filter(vehicle => vehicle.active), initial };
  }, [id]));
  if (failure) return <Card><ErrorState title="Данные для рейса не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  const { vehicles, initial } = data;
  if (initial && !isChangeable(initial.trip)) {
    return <Card><EmptyState title="Этот рейс уже нельзя изменить">
      <Link className="button secondary" href={`/carrier/trips/${id}`}>К рейсу</Link></EmptyState></Card>;
  }
  if (!initial && !vehicles.length) {
    return <Card><EmptyState title="Сначала добавьте автомобиль"><p>Маршрут рассчитывается по габаритам и массе машины.</p>
      <Link className="button primary" href="/carrier/fleet/new">Добавить автомобиль</Link></EmptyState></Card>;
  }
  return <TripForm vehicles={vehicles} initial={initial} />;
}

function TripForm({ vehicles, initial }: { vehicles: Vehicle[]; initial?: LoadedTrip }) {
  const router = useRouter();
  const commandKey = useCommandKey();
  const [form, setForm] = useState(() => initial ? toForm(initial.trip) : emptyTrip(vehicles.length === 1 ? vehicles[0].id : ""));
  const { formRef, errors, hasInvalid, check, reject } = useFormErrors(form, validateTrip);
  const [etag, setEtag] = useState(initial?.etag);
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const id = initial?.trip.id;
  const { stops } = form;
  const last = stops.length - 1;
  const change = (value: Partial<TripFormValue>) => setForm(current => ({ ...current, ...value }));
  const setStop = (key: string, value: Partial<StopForm>) =>
    setForm(current => ({ ...current, stops: current.stops.map(stop => stop.key === key ? { ...stop, ...value } : stop) }));
  const setRest = (key: string, value: Partial<RestForm>) =>
    change({ unavailable: form.unavailable.map(rest => rest.key === key ? { ...rest, ...value } : rest) });
  const swap = (index: number) => change({ stops: stops.map((stop, position) =>
    position === index ? stops[index + 1] : position === index + 1 ? stops[index] : stop) });
  const vehicle = vehicles.find(item => item.id === form.vehicleId);
  const gaps = vehicle ? vehicleGaps(vehicle).route : [];

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setFailure(undefined);
    if (!check()) return;
    setBusy(true);
    try {
      const body = toBody(form);
      const original = initial && toBody(toForm(initial.trip));
      const { searchRadiusKm, ...otherFields } = body;
      const radiusChanged = searchRadiusKm !== original?.searchRadiusKm;
      const { data } = readApiResponse(id
        ? original && radiusChanged &&
          JSON.stringify({ ...body, searchRadiusKm: original.searchRadiusKm }) === JSON.stringify(original)
          ? await api.PATCH("/api/v1/trips/{id}/search-radius", {
            params: { path: { id }, header: { "If-Match": etag! } }, body: { searchRadiusKm: Number(searchRadiusKm) },
          })
          : await api.PATCH("/api/v1/trips/{id}", {
            params: { path: { id }, header: { "If-Match": etag! } }, body: radiusChanged ? body : otherFields,
          })
        : await api.POST("/api/v1/trips", { params: { header: commandHeaders(commandKey(body)) }, body }));
      router.push(`/carrier/trips/${data!.id}`);
    } catch (error) {
      setBusy(false);
      if (id && isStale(error)) {
        try {
          setEtag((await loadTrip(id)).etag);
          setFailure("Рейс изменили в другом окне. Проверьте значения и сохраните ещё раз, чтобы заменить их.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        reject(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
        setFailure(tripFailure(error, { StateConflict: "Автомобиль отключён или рейс уже начат. Проверьте их состояние." }));
      }
    }
  }

  return <form ref={formRef} className="cargo-form" onSubmit={submit} noValidate>
    <Card className="panel form" role="group" aria-labelledby="vehicle-title">
      <h2 id="vehicle-title">Автомобиль</h2>
      <FormField id="vehicleId" label="На чём едете" error={errors.vehicleId}>
        {props => <Select {...props} value={form.vehicleId} onChange={event => change({ vehicleId: event.target.value })}>
          <option value="">Выберите автомобиль</option>
          {form.vehicleId && !vehicle && <option value={form.vehicleId}>Прежний автомобиль (отключён)</option>}
          {vehicles.map(item => <option key={item.id} value={item.id}>{vehicleTitle(item)}</option>)}
        </Select>}
      </FormField>
      {gaps.length > 0 && <p className="notice tone-warning">Рейс сохранится, но маршрут не построится. В <Link href={`/carrier/fleet/${form.vehicleId}/edit`}>данных машины</Link> нужно: {gaps.join(", ")}.</p>}
    </Card>
    {stops.map((stop, index) => <StopFields key={stop.key} path={`stops[${index}].visit`} value={stop} errors={errors}
      number={index + 1} onChange={value => setStop(stop.key, value)}
      actions={index > 0 && index < last && <div className="header-actions">
        <IconButton label={`Поднять остановку ${index + 1}`} disabled={index === 1} onClick={() => swap(index - 1)}><ArrowUp size={16} aria-hidden /></IconButton>
        <IconButton label={`Опустить остановку ${index + 1}`} disabled={index === last - 1} onClick={() => swap(index)}><ArrowDown size={16} aria-hidden /></IconButton>
        <IconButton label={`Удалить остановку ${index + 1}`} onClick={() => change({ stops: stops.filter(item => item.key !== stop.key) })}><Trash2 size={16} aria-hidden /></IconButton>
      </div>}>
      {index === 0 && <FormField id="departure" label="Выезд" description={`Время местное, ${timeZoneLabel(stop.timeZoneId)}`} error={errors.departure}>
        {props => <Input {...props} className="date" type="datetime-local" value={form.departure} onChange={event => change({ departure: event.target.value })} />}
      </FormField>}
      {index === last && <FormField id="latestEnd" label="Закончить не позже" description={`Время местное, ${timeZoneLabel(stop.timeZoneId)}`} error={errors.latestEnd}>
        {props => <Input {...props} className="date" type="datetime-local" value={form.latestEnd} onChange={event => change({ latestEnd: event.target.value })} />}
      </FormField>}
    </StopFields>)}
    <div className="form-actions">
      {([["Waypoint", "Добавить остановку", MapPin], ["Break", "Добавить отдых", Coffee]] as const).map(([kind, label, Icon]) =>
        <Button key={kind} variant="secondary" disabled={stops.length >= MAX_STOPS}
          onClick={() => change({ stops: [...stops.slice(0, -1), emptyStop(kind), stops[last]] })}><Icon size={16} aria-hidden />{label}</Button>)}
    </div>
    <Card className="panel form" role="group" aria-labelledby="rest-title">
      <div><h2 id="rest-title">Когда вы не едете</h2><p className="muted text-small">Сон и другие перерывы по часам. Время по старту, {timeZoneLabel(stops[0].timeZoneId)}</p></div>
      {form.unavailable.map((rest, index) => <div className="rest-row" key={rest.key}>
        <PeriodFields path={`unavailable[${index}]`} labels={[`Перерыв ${index + 1}, начало`, "Конец"]} value={rest}
          error={errors[`unavailable[${index}]`]} onChange={value => setRest(rest.key, value)} />
        <IconButton label={`Удалить перерыв ${index + 1}`} onClick={() => change({ unavailable: form.unavailable.filter(item => item.key !== rest.key) })}><Trash2 size={16} aria-hidden /></IconButton>
      </div>)}
      <Button variant="secondary" disabled={form.unavailable.length >= 100} onClick={() => change({ unavailable: [...form.unavailable, emptyRest()] })}><Plus size={16} aria-hidden />Добавить перерыв</Button>
    </Card>
    <Card className="panel form" role="group" aria-labelledby="matching-title">
      <div><h2 id="matching-title">Попутные грузы</h2><p className="muted text-small">Насколько можно отклониться от маршрута ради груза</p></div>
      <SearchRadiusField value={form.searchRadiusKm} error={errors.searchRadiusKm}
        onChange={searchRadiusKm => change({ searchRadiusKm })} />
      <div className="form-row">
        {([["maxExtraMeters", "extraKm", "Крюк до, км"], ["maxExtraSeconds", "extraMinutes", "Лишнее время до, мин"], ["frozenHorizonSeconds", "frozenMinutes", "Не менять ближайшие, мин"]] as const).map(([path, name, label]) =>
          <FormField key={path} id={path} label={label} error={errors[path]}>
            {props => <Input {...props} inputMode="decimal" value={form[name]} onChange={event => change({ [name]: event.target.value })} />}
          </FormField>)}
      </div>
      <details className="more" open={Object.keys(errors).some(path => path.startsWith("costs.")) || undefined}>
        <summary>Расходы на дорогу</summary>
        <div className="form">
          <p className="muted text-small">Помогут оценить, сколько останется после расходов. Можно не заполнять</p>
          <div className="cost-grid">{(Object.keys(costLabels) as (keyof typeof costLabels)[]).map(name =>
            <FormField key={name} id={`costs.${name}`} label={costLabels[name]} error={errors[`costs.${name}`]}>
              {props => <Input {...props} inputMode="decimal" value={form.costs[name]} onChange={event => change({ costs: { ...form.costs, [name]: event.target.value } })} />}
            </FormField>)}</div>
        </div>
      </details>
    </Card>
    {(failure || hasInvalid) && <p className="notice tone-danger" role="alert">{hasInvalid ? "Проверьте заполненные поля." : failure}</p>}
    <div className="form-actions">
      <Button type="submit" loading={busy}>Сохранить</Button>
      <Link className="button secondary" href={id ? `/carrier/trips/${id}` : "/carrier/trips"}>Отмена</Link>
    </div>
  </form>;
}

function StopFields({ path, number, value, errors, actions, children, onChange }: {
  path: string; number: number; value: StopForm; errors: FormErrors; actions: ReactNode; children: ReactNode;
  onChange: (change: Partial<StopForm>) => void;
}) {
  const inner = value.kind !== "Start" && value.kind !== "End";
  return <Card className="panel form" role="group" aria-labelledby={`${path}-title`}>
    <div className="row-between"><h2 id={`${path}-title`}><span className="stop-number">{number}</span>{stopKinds[value.kind]}</h2>{actions}</div>
    <AddressField path={path} value={value} error={errors[`${path}.place.displayAddress`]} onChange={onChange} />
    {children}
    {inner && <FormField id={`${path}.serviceSeconds`} label={value.kind === "Break" ? "Сколько отдыхаете, мин" : "Сколько стоите, мин"} error={errors[`${path}.serviceSeconds`]}>
      {props => <Input {...props} className="short" inputMode="numeric" value={value.serviceMinutes} onChange={event => onChange({ serviceMinutes: event.target.value })} />}
    </FormField>}
    {(inner || value.windowed) && <Checkbox label="Нужно быть здесь в определённое время" checked={value.windowed} onChange={event => onChange({ windowed: event.target.checked })} />}
    {value.windowed && <PeriodFields path={`${path}.window`} labels={["Не раньше", "Уехать не позже"]} value={value} error={errors[`${path}.window`]} onChange={onChange} />}
  </Card>;
}

function PeriodFields({ path, labels, value, error, onChange }: {
  path: string; labels: [string, string]; value: { start: string; end: string }; error?: string;
  onChange: (change: { start?: string; end?: string }) => void;
}) {
  return <div className="form-row">{(["start", "end"] as const).map((name, index) =>
    <FormField key={name} id={index ? `${path}.${name}` : path} label={labels[index]} error={index ? undefined : error}>
      {props => <Input {...props} aria-invalid={!!error || undefined} type="datetime-local" value={value[name]} onChange={event => onChange({ [name]: event.target.value })} />}
    </FormField>)}</div>;
}
