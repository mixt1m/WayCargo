"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent, type ReactNode } from "react";
import { Plus } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { Checkbox, FormField, Input, Select } from "@/components/ui/fields";
import { Button, Card, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { formatDecimal } from "@/lib/format";
import { useFormErrors } from "@/lib/use-form-errors";
import { api } from "@/session/session";
import { loadVehicle, vehicleFailure, type LoadedVehicle } from "./fleet-api";
import { emptyAxle, emptyVehicle, tareFromAxles, toBody, toForm, validateVehicle, type AxleForm, type VehicleFormValue } from "./vehicle-model";

export function VehicleEditor({ id }: { id: string }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadVehicle(id, signal), [id]));
  if (failure) return <Card><ErrorState title="Автомобиль не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.vehicle.active) {
    return <Card><EmptyState title="Отключённый автомобиль нельзя изменить">
      <Link className="button secondary" href={`/carrier/fleet/${id}`}>К автомобилю</Link></EmptyState></Card>;
  }
  return <VehicleForm initial={data} />;
}

export function VehicleForm({ initial }: { initial?: LoadedVehicle }) {
  const router = useRouter();
  const commandKey = useCommandKey();
  const [form, setForm] = useState(() => initial ? toForm(initial.vehicle) : emptyVehicle);
  const { formRef, errors, hasInvalid, check, reject } = useFormErrors(form, validateVehicle);
  const [etag, setEtag] = useState(initial?.etag);
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const id = initial?.vehicle.id;
  const tare = tareFromAxles(form);
  const change = (value: Partial<VehicleFormValue>) => setForm(current => ({ ...current, ...value }));
  const setAxle = (index: number, value: Partial<AxleForm>) =>
    change({ axles: form.axles.map((axle, position) => position === index ? { ...axle, ...value } : axle) });

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setFailure(undefined);
    if (!check()) return;
    setBusy(true);
    try {
      const body = toBody(form);
      const { data } = readApiResponse(id
        ? await api.PATCH("/api/v1/vehicles/{id}", { params: { path: { id }, header: { "If-Match": etag! } }, body })
        : await api.POST("/api/v1/vehicles", { params: { header: commandHeaders(commandKey(body)) }, body }));
      router.push(`/carrier/fleet/${data!.id}`);
    } catch (error) {
      setBusy(false);
      if (id && isStale(error)) {
        try {
          setEtag((await loadVehicle(id)).etag);
          setFailure("Автомобиль изменили в другом окне. Проверьте значения и сохраните ещё раз, чтобы заменить их.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        reject(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
        setFailure(vehicleFailure(error));
      }
    }
  }

  // One message covers a group of inputs: the first shows it, the others are only marked.
  const inputs = (path: string, fields: readonly [key: string, label: string, value: string, onChange: (value: string) => void][]): ReactNode =>
    <div className="form-row">{fields.map(([key, label, value, onChange], index) =>
      <FormField key={key} id={index ? `${path}.${key}` : path} label={label} error={index ? undefined : errors[path]}>
        {props => <Input {...props} aria-invalid={!!errors[path] || undefined} inputMode="decimal" value={value} onChange={event => onChange(event.target.value)} />}
      </FormField>)}</div>;
  const size = (name: "interior" | "exterior") => inputs(name, ([["length", "Длина, мм"], ["width", "Ширина, мм"], ["height", "Высота, мм"]] as const)
    .map(([key, label]) => [key, label, form[name][key], value => change({ [name]: { ...form[name], [key]: value } })]));

  return <form ref={formRef} className="cargo-form" onSubmit={submit} noValidate>
    <Card className="panel form" role="group" aria-labelledby="mass-title">
      <h2 id="mass-title">Кузов и масса</h2>
      <div className="form-row">
        <FormField id="box" label="Тип кузова">
          {props => <Select {...props} value={form.box ? "box" : "other"} onChange={event => change({ box: event.target.value === "box" })}>
            <option value="box">Прямоугольный фургон</option><option value="other">Другой</option></Select>}
        </FormField>
        <FormField id="maxPayloadKg" label="Грузоподъёмность, кг" error={errors.maxPayloadKg}>
          {props => <Input {...props} value={form.maxPayloadKg} inputMode="decimal" onChange={event => change({ maxPayloadKg: event.target.value })} />}
        </FormField>
        <FormField id="maxGrossKg" label="Полная масса, кг" error={errors.maxGrossKg}>
          {props => <Input {...props} value={form.maxGrossKg} inputMode="decimal" onChange={event => change({ maxGrossKg: event.target.value })} />}
        </FormField>
      </div>
      {!form.box && <FormField id="bodyKind" label="Какой кузов" description="Размещение грузов в таком кузове не рассчитывается автоматически" error={errors.bodyKind}>
        {props => <Input {...props} value={form.bodyKind} maxLength={100} placeholder="Например, бортовая платформа" onChange={event => change({ bodyKind: event.target.value })} />}
      </FormField>}
    </Card>
    <div className="two-columns">
      <Card className="panel form" role="group" aria-labelledby="interior-title">
        <div><h2 id="interior-title">Грузовой отсек внутри</h2><p className="muted text-small">По нему проверяется, поместится ли груз</p></div>
        {size("interior")}
        <Checkbox label="Задний проём во всю стенку" checked={form.fullDoor} onChange={event => change({ fullDoor: event.target.checked })} />
        {!form.fullDoor && inputs("door", ([["width", "Ширина проёма, мм"], ["height", "Высота проёма, мм"], ["left", "Отступ слева, мм"], ["bottom", "Отступ снизу, мм"]] as const)
          .map(([key, label]) => [key, label, form.door[key], value => change({ door: { ...form.door, [key]: value } })]))}
      </Card>
      <Card className="panel form" role="group" aria-labelledby="exterior-title">
        <div><h2 id="exterior-title">Внешние габариты машины</h2><p className="muted text-small">Без них не построить маршрут. Высота до 4100 мм, полная масса до 40 т</p></div>
        {size("exterior")}
      </Card>
    </div>
    <Card className="panel form" role="group" aria-labelledby="axles-title">
      <div><h2 id="axles-title">Оси</h2><p className="muted text-small">Нужны для расчёта размещения грузов, он работает для машин с двумя осями. Положение отсчитывается от передней стенки отсека, перед ней — со знаком минус</p></div>
      {form.axles.map((axle, index) => <div className="form-row" role="group" aria-label={`Ось ${index + 1}`} key={index}>
        {([["x", "Положение, мм"], ["tare", "Нагрузка пустой машины, кг"], ["max", "Предельная нагрузка, кг"]] as const).map(([key, label]) =>
          <FormField key={key} id={`supports.${index}.${key}`} label={`Ось ${index + 1}. ${label}`}>
            {props => <Input {...props} aria-invalid={!!errors.supports || undefined} aria-describedby={errors.supports ? "supports-error" : undefined}
              value={axle[key]} onChange={event => setAxle(index, { [key]: event.target.value })} />}
          </FormField>)}
      </div>)}
      {errors.supports && <p id="supports-error" className="error">{errors.supports}</p>}
      <div className="row-between">
        <Button variant="secondary" disabled={form.axles.length >= 16} onClick={() => change({ axles: [...form.axles, emptyAxle] })}><Plus size={16} aria-hidden />Добавить ось</Button>
        {tare && <p>Вес пустой машины: <strong>{formatDecimal(tare)} кг</strong></p>}
      </div>
      {!tare && <FormField id="tareKg" label="Вес пустой машины, кг" description="Если заполнить оси, посчитается сам" error={errors.tareKg}>
        {props => <Input {...props} className="short" value={form.tareKg} inputMode="decimal" onChange={event => change({ tareKg: event.target.value })} />}
      </FormField>}
    </Card>
    <Card className="panel form" role="group" aria-labelledby="conditions-title">
      <h2 id="conditions-title">Условия перевозки</h2>
      {inputs("operatingRange", [["min", "Температура от, °C", form.minCelsius, value => change({ minCelsius: value })],
        ["max", "До, °C", form.maxCelsius, value => change({ maxCelsius: value })]])}
      <FormField id="tags" label="Свойства машины" description="Через запятую, например: химия. Грузы, которым это запрещено, не попадут в подбор" error={errors.tags}>
        {props => <Input {...props} value={form.tags} onChange={event => change({ tags: event.target.value })} />}
      </FormField>
    </Card>
    {(failure || hasInvalid) && <p className="notice tone-danger" role="alert">{hasInvalid ? "Проверьте заполненные поля." : failure}</p>}
    <div className="form-actions">
      <Button type="submit" loading={busy}>Сохранить</Button>
      <Link className="button secondary" href={id ? `/carrier/fleet/${id}` : "/carrier/fleet"}>Отмена</Link>
    </div>
  </form>;
}
