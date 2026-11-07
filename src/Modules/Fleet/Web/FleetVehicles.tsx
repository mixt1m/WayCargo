"use client";

import { useEffect, useRef, useState } from "react";
import type { FormEvent } from "react";

import { FleetProblem } from "./fleet-api";
import type { FleetApi, Vehicle, VehicleSpecification } from "./fleet-api";

const labels: Record<string, string> = {
  bodyKind: "Тип кузова", maxPayloadKg: "Грузоподъёмность", maxGrossKg: "Полная масса",
  tareKg: "Масса тары", interior: "Грузовая зона", exterior: "Внешние габариты",
  door: "Задний проём", supports: "Опоры", operatingRange: "Температурный диапазон", tags: "Метки"
};

function errorMessage(error: unknown): string {
  if (error instanceof FleetProblem) {
    switch (error.status) {
      case 401: return "Сессия истекла. Войдите снова.";
      case 403: return "Управление машинами доступно перевозчику с подтверждённой почтой.";
      case 404: return "Машина недоступна.";
      case 409: return "Операция конфликтует с текущим состоянием машины, обязательствами рейса или предыдущим запросом.";
      case 412: return "Машина изменилась. Откройте её заново и проверьте данные.";
      case 422: return "Проверьте поля: " + Object.keys(error.errors ?? {})
        .map(field => labels[field] ?? field).join(", ");
    }
  }

  return "Запрос не выполнен. Повторите попытку.";
}

export function FleetVehicles({ api }: { api: FleetApi }) {
  const [vehicles, setVehicles] = useState<Vehicle[]>([]);
  const [cursor, setCursor] = useState<string | null>(null);
  const [selected, setSelected] = useState<Vehicle | null>(null);
  const [eligible, setEligible] = useState<boolean | null>(null);
  const [creating, setCreating] = useState(false);
  const [busy, setBusy] = useState(false);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState("");
  const [status, setStatus] = useState("");
  const [formRevision, setFormRevision] = useState(0);
  const inFlight = useRef(false);
  const retry = useRef<{ fingerprint: string; key: string } | null>(null);

  useEffect(() => {
    let current = true;
    api.list().then(page => {
      if (current) {
        setVehicles(page.items);
        setCursor(page.nextCursor);
        setLoaded(true);
      }
    }).catch(error => {
      if (current) {
        setError(errorMessage(error));
      }
    });
    return () => { current = false; };
  }, [api]);

  async function run(action: () => Promise<void>) {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    setError("");
    setStatus("");
    try {
      await action();
    } catch (error) {
      setError(errorMessage(error));
    } finally {
      inFlight.current = false;
      setBusy(false);
    }
  }

  function keyFor(fingerprint: string) {
    if (retry.current?.fingerprint !== fingerprint) {
      retry.current = { fingerprint, key: crypto.randomUUID() };
    }
    return retry.current.key;
  }

  async function loadPage(after?: string) {
    const page = await api.list(after);
    setVehicles(previous => after
      ? Array.from(new Map([...previous, ...page.items].map(vehicle => [vehicle.id, vehicle])).values())
      : page.items);
    setCursor(page.nextCursor);
    setLoaded(true);
  }

  async function open(vehicle: Vehicle) {
    const details = await api.get(vehicle.id);
    setSelected(details.vehicle);
    setEligible(details.eligible);
    setCreating(false);
    setFormRevision(previous => previous + 1);
    setVehicles(previous => previous.map(item => item.id === vehicle.id ? details.vehicle : item));
  }

  function applySaved(vehicle: Vehicle) {
    retry.current = null;
    setCreating(false);
    setSelected(vehicle);
    setEligible(vehicle.active ? eligible : false);
    setFormRevision(previous => previous + 1);
    setVehicles(previous => previous.some(item => item.id === vehicle.id)
      ? previous.map(item => item.id === vehicle.id ? vehicle : item)
      : [...previous, vehicle]);
  }

  async function save(spec: VehicleSpecification) {
    await run(async () => {
      const saved = creating
        ? await api.create(spec, keyFor(`create:${JSON.stringify(spec)}`))
        : await api.revise(selected!, spec);
      applySaved(saved);
      setStatus("Спецификация сохранена.");
      const details = await api.get(saved.id);
      setEligible(details.eligible);
    });
  }

  async function deactivate(vehicle: Vehicle) {
    if (!window.confirm("Деактивировать машину?")) return;
    await run(async () => {
      const saved = await api.deactivate(vehicle, keyFor(`deactivate:${vehicle.id}:${vehicle.version}`));
      applySaved(saved);
      setStatus("Машина деактивирована.");
    });
  }

  return (
    <section aria-label="Управление машинами" aria-busy={busy}>
      <h1>Мои машины</h1>
      <button type="button" disabled={busy || !loaded} onClick={() => {
        setCreating(true);
        setSelected(null);
        setEligible(null);
        setError("");
        setStatus("");
        setFormRevision(previous => previous + 1);
      }}>Добавить машину</button>
      {error && <p role="alert">{error}</p>}
      {status && <p role="status">{status}</p>}
      {!loaded && !error && <p>Загрузка…</p>}
      {!loaded && error && <button type="button" disabled={busy}
        onClick={() => void run(() => loadPage())}>Повторить загрузку</button>}
      {loaded && vehicles.length === 0 && <p>У вас пока нет машин.</p>}
      <ul>
        {vehicles.map(vehicle => <li key={vehicle.id}>
          <button type="button" disabled={busy} onClick={() => void run(() => open(vehicle))}>
            {vehicle.bodyKind} · {vehicle.maxPayloadKg} кг · {vehicle.active ? "активна" : "деактивирована"}
          </button>
        </li>)}
      </ul>
      {cursor && <button type="button" disabled={busy}
        onClick={() => void run(() => loadPage(cursor))}>Показать ещё</button>}
      {(creating || selected) && <>
        <h2>{creating ? "Новая машина" : "Спецификация машины"}</h2>
        {selected && <>
          <p>Допуск к перевозке: {eligible === null ? "статус недоступен" : eligible ? "подтверждён" : "отсутствует"}</p>
          <button type="button" disabled={busy} onClick={() => void run(() => open(selected))}>Обновить данные</button>
          {selected.active && <button type="button" disabled={busy}
            onClick={() => void deactivate(selected)}>Деактивировать</button>}
        </>}
        <VehicleForm key={formRevision} vehicle={selected} busy={busy} onSave={save} />
      </>}
    </section>
  );
}

const sizeFields = [
  ["lengthMm", "Длина, мм"], ["widthMm", "Ширина, мм"], ["heightMm", "Высота, мм"]
] as const;
const doorFields = [
  ["leftMm", "Отступ слева, мм"], ["bottomMm", "Отступ снизу, мм"],
  ["widthMm", "Ширина, мм"], ["heightMm", "Высота, мм"]
] as const;
const temperatureFields = [["minCelsius", "Минимум, °C"], ["maxCelsius", "Максимум, °C"]] as const;

function VehicleForm({ vehicle, busy, onSave }: {
  vehicle: Vehicle | null; busy: boolean; onSave: (spec: VehicleSpecification) => Promise<void>;
}) {
  const [supports, setSupports] = useState(() =>
    (vehicle?.supports ?? []).map((value, key) => ({ key, value })));
  const nextSupportKey = useRef(supports.length);
  const [formError, setFormError] = useState("");

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    const field = (name: string) => String(data.get(name) ?? "").trim();
    const decimal = (name: string) => field(name).replace(",", ".");
    function group<K extends string, V>(name: string, fields: readonly (readonly [K, string])[],
      parse: (name: string) => V): Record<K, V> | null {
      const values = fields.map(([key]) => field(`${name}.${key}`));
      if (values.every(value => !value)) return null;
      if (values.some(value => !value)) throw new Error(labels[name]);
      return Object.fromEntries(fields.map(([key]) => [key, parse(`${name}.${key}`)])) as Record<K, V>;
    }

    try {
      const integer = (name: string) => Number(field(name));
      const spec: VehicleSpecification = {
        bodyKind: field("bodyKind"),
        maxPayloadKg: decimal("maxPayloadKg"),
        maxGrossKg: decimal("maxGrossKg"),
        tareKg: decimal("tareKg") || null,
        interior: group("interior", sizeFields, integer),
        exterior: group("exterior", sizeFields, integer),
        door: group("door", doorFields, integer),
        operatingRange: group("operatingRange", temperatureFields, decimal),
        supports: supports.map(({ key }) => ({
          xmm: integer(`x.${key}`), tareReactionKg: decimal(`tare.${key}`), maxReactionKg: decimal(`max.${key}`)
        })),
        tags: Array.from(data.getAll("tag"), value => String(value).trim()).filter(Boolean)
      };
      setFormError("");
      void onSave(spec);
    } catch (error) {
      setFormError("Заполните все поля группы «" + (error as Error).message + "» или оставьте её пустой.");
    }
  }

  const [tags, setTags] = useState(() => vehicle?.tags ?? []);
  const inactive = vehicle?.active === false;
  const massPattern = "[0-9]{1,15}([.,][0-9]{1,3})?";
  const temperaturePattern = "-?[0-9]+([.,][0-9]+)?";

  function groupFields<K extends string>(name: string, fields: readonly (readonly [K, string])[],
    values: Record<K, string | number> | null | undefined, decimal = false) {
    return <fieldset>
      <legend>{labels[name]}</legend>
      {fields.map(([key, text]) => <label key={key}>{text}
        <input name={`${name}.${key}`} type={decimal ? "text" : "number"}
          inputMode={decimal ? "decimal" : "numeric"} pattern={decimal ? temperaturePattern : undefined}
          min={decimal ? undefined : key === "leftMm" || key === "bottomMm" ? 0 : 1}
          max={decimal ? undefined : 2147483647} step={decimal ? undefined : 1}
          defaultValue={values?.[key]} />
      </label>)}
    </fieldset>;
  }

  return <form onSubmit={submit}>
    {formError && <p role="alert">{formError}</p>}
    <fieldset disabled={busy || inactive}>
      <legend>Характеристики</legend>
      <label>Тип кузова<input name="bodyKind" defaultValue={vehicle?.bodyKind} required maxLength={100} /></label>
      {(["maxPayloadKg", "maxGrossKg", "tareKg"] as const).map(name => <label key={name}>{labels[name]}, кг
        <input name={name} defaultValue={vehicle?.[name] ?? undefined} required={name !== "tareKg"}
          inputMode="decimal" pattern={massPattern} />
      </label>)}
      {groupFields("interior", sizeFields, vehicle?.interior)}
      {groupFields("door", doorFields, vehicle?.door)}
      {groupFields("exterior", sizeFields, vehicle?.exterior)}
      {groupFields("operatingRange", temperatureFields, vehicle?.operatingRange, true)}
      <fieldset>
        <legend>Опоры</legend>
        {supports.map(({ key, value }, index) => <fieldset key={key}>
          <legend>Опора {index + 1}</legend>
          <label>Позиция от передней стенки, мм<input name={`x.${key}`} defaultValue={value.xmm}
            type="number" step={1} min={-2147483648} max={2147483647} required /></label>
          <label>Реакция с тарой, кг<input name={`tare.${key}`} defaultValue={value.tareReactionKg}
            inputMode="decimal" pattern={massPattern} required /></label>
          <label>Предельная реакция, кг<input name={`max.${key}`} defaultValue={value.maxReactionKg}
            inputMode="decimal" pattern={massPattern} required /></label>
          <button type="button" onClick={() => setSupports(previous => previous.filter(row => row.key !== key))}>
            Удалить опору
          </button>
        </fieldset>)}
        <button type="button" disabled={supports.length >= 16} onClick={() => {
          const key = nextSupportKey.current++;
          setSupports(previous => [...previous, { key, value: { xmm: 0, tareReactionKg: "", maxReactionKg: "" } }]);
        }}>
          Добавить опору
        </button>
      </fieldset>
      <fieldset>
        <legend>Метки</legend>
        {tags.map((tag, index) => <label key={index}>Метка {index + 1}
          <input name="tag" value={tag} maxLength={100} onChange={event => {
            const value = event.currentTarget.value;
            setTags(previous => previous.map((entry, position) => position === index ? value : entry));
          }} />
          <button type="button" onClick={() => setTags(previous => previous.filter((_, position) => position !== index))}>
            Удалить метку
          </button>
        </label>)}
        <button type="button" disabled={tags.length >= 32}
          onClick={() => setTags(previous => [...previous, ""])}>Добавить метку</button>
      </fieldset>
      {!inactive && <button type="submit">Сохранить</button>}
    </fieldset>
  </form>;
}
