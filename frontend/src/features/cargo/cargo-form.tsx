"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent } from "react";
import { Plus, Trash2 } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { AddressField } from "@/components/map/address-field";
import { Checkbox, FormField, Input, Select, Textarea } from "@/components/ui/fields";
import { Button, Card, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { timeZoneLabel } from "@/lib/time-zones";
import { useFormErrors, type FormErrors } from "@/lib/use-form-errors";
import { api } from "@/session/session";
import { loadCargo, type LoadedCargo } from "./cargo-api";
import { AI_DESCRIPTION_NOTICE, CargoDescriptionSuggestion } from "./cargo-description-suggestion";
import {
  canTip, descriptionRequest, emptyCargo, emptyGroup, isEditable, serverErrors, tipping, toBody, toForm, validateCargo,
  type GroupForm, type VisitForm,
} from "./cargo-model";

export function CargoEditor({ id }: { id: string }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadCargo(id, signal), [id]));
  if (failure) return <Card><ErrorState title="Груз не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!isEditable(data.cargo.state)) {
    return <Card><EmptyState title="Этот груз уже нельзя изменить">
      <Link className="button secondary" href={`/shipper/cargo/${id}`}>К грузу</Link>
    </EmptyState></Card>;
  }
  return <CargoForm initial={data} />;
}

export function CargoForm({ initial }: { initial?: LoadedCargo }) {
  const router = useRouter();
  const commandKey = useCommandKey();
  const [form, setForm] = useState(() => initial ? toForm(initial.cargo) : emptyCargo());
  const { formRef, errors, hasInvalid, check, reject } = useFormErrors(form, validateCargo);
  const [etag, setEtag] = useState(initial?.etag);
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [usedAiDescription, setUsedAiDescription] = useState(false);
  const aiRequest = descriptionRequest(form);
  const aiRequestKey = aiRequest && JSON.stringify([aiRequest, form.groups.map(group =>
    [group.box ? null : group.shape, group.tags, group.incompatibleTags])]);
  const id = initial?.cargo.id;
  const setVisit = (name: "pickup" | "delivery") => (change: Partial<VisitForm>) =>
    setForm(current => ({ ...current, [name]: { ...current[name], ...change } }));
  const setGroup = (key: string, change: Partial<GroupForm>) =>
    setForm(current => ({ ...current, groups: current.groups.map(group => group.key === key ? { ...group, ...change } : group) }));

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setFailure(undefined);
    if (!check()) return;

    setBusy(true);
    try {
      const body = toBody(form);
      const { data } = readApiResponse(id
        ? await api.PATCH("/api/v1/cargo/{id}", { params: { path: { id }, header: { "If-Match": etag! } }, body })
        : await api.POST("/api/v1/cargo", { params: { header: commandHeaders(commandKey(body)) }, body }));
      router.push(`/shipper/cargo/${data!.id}`);
    } catch (error) {
      setBusy(false);
      if (id && isStale(error)) {
        try {
          setEtag((await loadCargo(id)).etag);
          setFailure("Груз изменили в другом окне. Проверьте значения и сохраните ещё раз, чтобы заменить их.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        reject(serverErrors(fieldErrors(error)));
        setFailure(errorMessage(error));
      }
    }
  }

  return <form ref={formRef} className="cargo-form" onSubmit={submit} noValidate>
    {initial?.cargo.state === "Published" && <p className="notice tone-warning">
      Груз опубликован. После изменения текущие отклики станут недействительными, перевозчикам придётся откликнуться снова.</p>}
    <Card className="panel form">
      <h2>О грузе</h2>
      <div className="form-row wide-first">
        <FormField id="title" label="Название" error={errors.title}>
          {props => <Input {...props} value={form.title} maxLength={120} placeholder="Например, мебель на паллетах" onChange={event => setForm({ ...form, title: event.target.value })} />}
        </FormField>
        <FormField id="price" label="Цена перевозки, ₽" error={errors.price}>
          {props => <Input {...props} value={form.price} inputMode="decimal" onChange={event => setForm({ ...form, price: event.target.value })} />}
        </FormField>
      </div>
      <FormField id="description" label="Описание" description="Видно всем перевозчикам. Не указывайте здесь телефон и точный адрес" error={errors.description}>
        {props => <Textarea {...props} value={form.description} rows={3} maxLength={2000} onChange={event => setForm({ ...form, description: event.target.value })} />}
      </FormField>
      {usedAiDescription && form.description && <p className="muted text-small">{AI_DESCRIPTION_NOTICE}</p>}
      <CargoDescriptionSuggestion key={aiRequestKey} body={aiRequest} hasDescription={!!form.description.trim()}
        onUse={description => { setForm(current => ({ ...current, description })); setUsedAiDescription(true); }} />
    </Card>
    <div className="two-columns">
      <VisitFields title="Погрузка" path="pickup" value={form.pickup} errors={errors} onChange={setVisit("pickup")} />
      <VisitFields title="Выгрузка" path="delivery" value={form.delivery} errors={errors} onChange={setVisit("delivery")} />
    </div>
    {form.groups.map((group, index) => <GroupFields key={group.key} index={index} value={group} errors={errors}
      onChange={change => setGroup(group.key, change)}
      onRemove={form.groups.length > 1 ? () => setForm({ ...form, groups: form.groups.filter(item => item !== group) }) : undefined} />)}
    {errors.groups && <p className="notice tone-danger">{errors.groups}</p>}
    <div><Button variant="secondary" disabled={form.groups.length >= 50} onClick={() => setForm({ ...form, groups: [...form.groups, emptyGroup()] })}>
      <Plus size={16} aria-hidden />Добавить другие места</Button></div>
    {(failure || hasInvalid) && <p className="notice tone-danger" role="alert">{hasInvalid ? "Проверьте заполненные поля." : failure}</p>}
    <div className="form-actions">
      <Button type="submit" loading={busy}>{id ? "Сохранить" : "Сохранить черновик"}</Button>
      <Link className="button secondary" href={id ? `/shipper/cargo/${id}` : "/shipper/cargo"}>Отмена</Link>
    </div>
  </form>;
}

function VisitFields({ title, path, value, errors, onChange }: {
  title: string; path: "pickup" | "delivery"; value: VisitForm; errors: FormErrors; onChange: (change: Partial<VisitForm>) => void;
}) {
  const windowError = errors[`${path}.window`];
  return <Card className="panel form" role="group" aria-labelledby={`${path}-title`}>
    <h2 id={`${path}-title`}>{title}</h2>
    <AddressField path={path} description="После публикации точный адрес смогут увидеть авторизованные активные перевозчики." value={value} error={errors[`${path}.place.displayAddress`]} onChange={onChange} />
    <FormField id={`${path}.locality`} label="Город или посёлок" description="Видно всем перевозчикам" error={errors[`${path}.locality`]}>
      {props => <Input {...props} value={value.locality} maxLength={100} onChange={event => onChange({ locality: event.target.value })} />}
    </FormField>
    <div className="form-row">
      <FormField id={`${path}.window`} label="Не раньше" error={windowError}>
        {props => <Input {...props} type="datetime-local" value={value.start} onChange={event => onChange({ start: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.window.end`} label="Не позже">
        {props => <Input {...props} aria-invalid={!!windowError || undefined} type="datetime-local" value={value.end} onChange={event => onChange({ end: event.target.value })} />}
      </FormField>
    </div>
    <p className="muted text-small">Время на месте: {timeZoneLabel(value.timeZoneId)}</p>
    <FormField id={`${path}.serviceSeconds`} label={`${title}, минут`} error={errors[`${path}.serviceSeconds`]}>
      {props => <Input {...props} className="short" value={value.serviceMinutes} inputMode="numeric" onChange={event => onChange({ serviceMinutes: event.target.value })} />}
    </FormField>
  </Card>;
}

function GroupFields({ index, value, errors, onChange, onRemove }: {
  index: number; value: GroupForm; errors: FormErrors; onChange: (change: Partial<GroupForm>) => void; onRemove?: () => void;
}) {
  const path = `groups[${index}]`;
  const error = (field: string) => errors[`${path}.${field}`];
  const sizeError = error("size");
  const title = `Группа грузовых мест ${index + 1}`;
  const extra = !!(value.minCelsius || value.maxCelsius || value.tags || value.incompatibleTags || !value.uniformMass || !value.constraintsKnown
    || error("requiredTemperature") || error("tags") || error("incompatibleTags"));
  return <Card className="panel form" role="group" aria-labelledby={`${path}-title`}>
    <div className="row-between">
      <div><h2 id={`${path}-title`}>{title}</h2><p className="muted text-small">Одинаковые места: размеры и вес указаны для одного</p></div>
      {onRemove && <Button variant="ghost" onClick={onRemove} aria-label={`Удалить: ${title}`}><Trash2 size={16} aria-hidden />Удалить</Button>}
    </div>
    <div className="form-row">
      <FormField id={`${path}.quantity`} label="Количество" error={error("quantity")}>
        {props => <Input {...props} value={value.quantity} inputMode="numeric" onChange={event => onChange({ quantity: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.massKg`} label="Вес, кг" error={error("massKg")}>
        {props => <Input {...props} value={value.massKg} inputMode="decimal" onChange={event => onChange({ massKg: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.box`} label="Форма">
        {props => <Select {...props} value={value.box ? "box" : "other"} onChange={event => onChange({ box: event.target.value === "box" })}>
          <option value="box">Прямоугольная</option><option value="other">Другая</option>
        </Select>}
      </FormField>
    </div>
    {value.box ? <div className="form-row">
      <FormField id={`${path}.size`} label="Длина, мм" error={sizeError}>
        {props => <Input {...props} value={value.length} inputMode="numeric" onChange={event => onChange({ length: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.size.width`} label="Ширина, мм">
        {props => <Input {...props} aria-invalid={!!sizeError || undefined} value={value.width} inputMode="numeric" onChange={event => onChange({ width: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.size.height`} label="Высота, мм">
        {props => <Input {...props} aria-invalid={!!sizeError || undefined} value={value.height} inputMode="numeric" onChange={event => onChange({ height: event.target.value })} />}
      </FormField>
    </div> : <>
      <div className="form-row">
        <FormField id={`${path}.shape`} label="Какая форма" error={error("shape")}>
          {props => <Input {...props} value={value.shape} maxLength={32} placeholder="Например, рулон" onChange={event => onChange({ shape: event.target.value })} />}
        </FormField>
        <FormField id={`${path}.declaredVolumeM3`} label="Объём, м³" error={error("declaredVolumeM3")}>
          {props => <Input {...props} value={value.volume} inputMode="decimal" onChange={event => onChange({ volume: event.target.value })} />}
        </FormField>
      </div>
      <p className="muted text-small">Размещение таких мест в кузове не рассчитывается автоматически.</p>
    </>}
    <div className="form-row">
      <Checkbox label="Можно класть на бок" checked={canTip(value)} onChange={event => onChange({ orientations: tipping(event.target.checked) })} />
      <Checkbox label="Можно ставить сверху другие места" checked={value.stackable} onChange={event => onChange({ stackable: event.target.checked })} />
      {value.stackable && <FormField id={`${path}.maxTopMassKg`} label="Выдержит сверху, кг" error={error("maxTopMassKg")}>
        {props => <Input {...props} value={value.maxTopMassKg} inputMode="decimal" onChange={event => onChange({ maxTopMassKg: event.target.value })} />}
      </FormField>}
    </div>
    <details className="more" open={extra}>
      <summary>Температура и особые условия</summary>
      <div className="form">
        <div className="form-row">
          <FormField id={`${path}.requiredTemperature`} label="Температура от, °C" error={error("requiredTemperature")}>
            {props => <Input {...props} value={value.minCelsius} onChange={event => onChange({ minCelsius: event.target.value })} />}
          </FormField>
          <FormField id={`${path}.requiredTemperature.max`} label="До, °C">
            {props => <Input {...props} value={value.maxCelsius} onChange={event => onChange({ maxCelsius: event.target.value })} />}
          </FormField>
        </div>
        <div className="form-row">
          <FormField id={`${path}.tags`} label="Свойства груза" description="Через запятую, например: продукты" error={error("tags")}>
            {props => <Input {...props} value={value.tags} onChange={event => onChange({ tags: event.target.value })} />}
          </FormField>
          <FormField id={`${path}.incompatibleTags`} label="Нельзя везти вместе с" description="Через запятую, например: химия" error={error("incompatibleTags")}>
            {props => <Input {...props} value={value.incompatibleTags} onChange={event => onChange({ incompatibleTags: event.target.value })} />}
          </FormField>
        </div>
        <Checkbox label="Вес распределён неравномерно" checked={!value.uniformMass} onChange={event => onChange({ uniformMass: !event.target.checked })} />
        <Checkbox label="Есть условия, которых нет в форме" checked={!value.constraintsKnown} onChange={event => onChange({ constraintsKnown: !event.target.checked })} />
        {(!value.uniformMass || !value.constraintsKnown) && <p className="notice tone-warning">
          Размещение в кузове не рассчитается автоматически. Опишите условия в поле «Описание».</p>}
      </div>
    </details>
  </Card>;
}
