"use client";

import Link from "next/link";
import { useCallback, useState, type FormEvent } from "react";
import { ArrowLeft, Pencil } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { FormField, Input } from "@/components/ui/fields";
import { ConfirmDialog, Dialog } from "@/components/ui/interactive";
import { Button, Card, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { formatCelsius, formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { fromLocalInput, timeZoneLabel, toLocalInput } from "@/lib/time-zones";
import { api } from "@/session/session";
import { CargoApplications } from "@/features/applications/cargo-applications";
import { loadCargo, type LoadedCargo } from "./cargo-api";
import { cargoStates, isCancellable, isEditable, isPublishable, type CargoDetails } from "./cargo-model";

const MAX_PUBLICATION_MS = 30 * 86_400_000;

export function CargoView({ id }: { id: string }) {
  const { data, failure, reload, replace } = useResource(useCallback((signal: AbortSignal) => loadCargo(id, signal), [id]));
  const back = <Link className="back-link" href="/shipper/cargo"><ArrowLeft size={16} aria-hidden />Мои грузы</Link>;
  if (failure) return <>{back}<Card><ErrorState title="Груз не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card></>;
  if (!data) return <>{back}<Card className="panel"><Spinner /></Card></>;

  const { cargo } = data;
  const { label, tone } = cargoStates[cargo.state];
  return <>
    {back}
    <PageHeader title={cargo.title}><div className="header-actions">
      {isCancellable(cargo.state) && <CancelCargo loaded={data} onChange={replace} />}
      {isEditable(cargo.state) && <Link className="button secondary" href={`/shipper/cargo/${id}/edit`}><Pencil size={16} aria-hidden />Изменить</Link>}
      {isPublishable(cargo.state) && <Dialog title="Публикация груза" description="Перевозчики увидят груз без точных адресов и вашего телефона."
        trigger={<Button>{cargo.state === "Expired" ? "Опубликовать снова" : "Опубликовать"}</Button>}>
        <PublishForm loaded={data} onChange={replace} />
      </Dialog>}
    </div></PageHeader>
    <div className="cargo-layout">
      <div className="stack">
        <Card className="panel"><h2>Маршрут</h2><ol className="timeline">
          <Stop title="Погрузка" visit={cargo.pickup} /><Stop title="Выгрузка" visit={cargo.delivery} />
        </ol></Card>
        {cargo.state !== "Draft" && <Card className="panel"><h2>Отклики перевозчиков</h2>
          <CargoApplications key={cargo.version} cargoId={id} cargoTitle={cargo.title} onApproved={reload} /></Card>}
        <Places cargo={cargo} />
      </div>
      <Card className="panel summary">
        <StatusBadge tone={tone}>{label}</StatusBadge>
        <p className="price">{formatRubles(cargo.price)}</p>
        <dl className="details">
          <div><dt>Мест</dt><dd>{cargo.pieceCount}</dd></div>
          <div><dt>Вес</dt><dd>{formatDecimal(cargo.totalMassKg)} кг</dd></div>
          <div><dt>Объём</dt><dd>{formatDecimal(cargo.totalVolumeM3)} м³</dd></div>
          {cargo.expiresAt && (cargo.state === "Published" || cargo.state === "Expired") && <div>
            <dt>{cargo.state === "Published" ? "Виден до" : "Был виден до"}</dt>
            <dd>{formatDateTime(cargo.expiresAt, cargo.pickup.place.timeZoneId)}</dd></div>}
        </dl>
        {cargo.assignedOrderId && <Link className="button primary matching-link" href={`/shipper/orders/${cargo.assignedOrderId}`}>Открыть заказ</Link>}
        {cargo.description && <p className="description">{cargo.description}</p>}
      </Card>
    </div>
  </>;
}

function Stop({ title, visit }: { title: string; visit: CargoDetails["pickup"] }) {
  const zone = visit.place.timeZoneId;
  return <li><small>{title} · {Math.round(Number(visit.serviceSeconds) / 60)} мин</small>
    <strong>{visit.locality}</strong><p>{visit.place.displayAddress}</p>
    <p>{formatWindow(visit.window, zone)} <span className="muted">· {timeZoneLabel(zone)}</span></p></li>;
}

function Places({ cargo }: { cargo: CargoDetails }) {
  return <Card className="panel"><h2>Места</h2><Table label="Места груза">
    <thead><tr><th scope="col">Количество</th><th scope="col">Размеры, мм</th><th scope="col">Вес места</th><th scope="col">Условия</th></tr></thead>
    <tbody>{cargo.groups.map(group => {
      const conditions = [
        group.allowedOrientations.length === 6 ? "можно на бок" : "не класть на бок",
        group.stackable ? `сверху до ${formatDecimal(group.maxTopMassKg ?? "0")} кг` : "ничего не ставить сверху",
        group.requiredTemperature && `от ${formatCelsius(group.requiredTemperature.minCelsius)} до ${formatCelsius(group.requiredTemperature.maxCelsius)} °C`,
        group.tags.length > 0 && group.tags.join(", "),
        group.incompatibleTags.length > 0 && `не вместе с: ${group.incompatibleTags.join(", ")}`,
        !group.uniformMass && "вес распределён неравномерно",
        !group.constraintsKnown && "есть особые условия",
      ].filter(Boolean).join(" · ");
      return <tr key={group.id}><td>{group.quantity} шт.</td>
        <td>{group.size ? `${group.size.lengthMm} × ${group.size.widthMm} × ${group.size.heightMm}`
          : <>{group.shape}<small>{formatDecimal(group.volumeM3)} м³</small></>}</td>
        <td className="no-wrap">{formatDecimal(group.massKg)} кг</td><td>{conditions}</td></tr>;
    })}</tbody>
  </Table></Card>;
}

type ActionProps = { loaded: LoadedCargo; onChange: (loaded: LoadedCargo) => void };

async function describeFailure(error: unknown, id: string, onChange: ActionProps["onChange"]): Promise<string> {
  if (!isStale(error)) return errorMessage(error);
  try {
    onChange(await loadCargo(id));
    return "Груз изменили в другом окне. Показаны новые данные, проверьте их и повторите.";
  } catch (reload) {
    return errorMessage(reload);
  }
}

function CancelCargo({ loaded: { cargo, etag }, onChange }: ActionProps) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  async function confirm() {
    setBusy(true);
    setFailure(undefined);
    try {
      const response = readApiResponse(await api.POST("/api/v1/cargo/{id}/cancel", {
        params: { path: { id: cargo.id }, header: { ...commandHeaders(commandKey(etag)), "If-Match": etag } },
      }));
      onChange({ cargo: response.data!, etag: response.etag! });
    } catch (error) {
      setFailure(await describeFailure(error, cargo.id, onChange));
      setBusy(false);
    }
  }
  return <ConfirmDialog trigger={<Button variant="secondary">Отменить груз</Button>} title="Отменить груз?"
    description={cargo.state === "Published" ? "Груз пропадёт из поиска, отклики закроются. Вернуть его нельзя." : "Вернуть отменённый груз нельзя."}
    confirmLabel="Отменить груз" cancelLabel="Не отменять" busy={busy} error={failure} onConfirm={() => void confirm()} />;
}

function PublishForm({ loaded: { cargo, etag }, onChange }: ActionProps) {
  const commandKey = useCommandKey();
  const zone = cargo.pickup.place.timeZoneId;
  const pickupEnd = Date.parse(cargo.pickup.window.end);
  const [openedAt] = useState(() => Date.now());
  const [until, setUntil] = useState(() => toLocalInput(new Date(Math.min(pickupEnd, openedAt + MAX_PUBLICATION_MS)).toISOString(), zone));
  const [error, setError] = useState<string>();
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);

  if (pickupEnd <= openedAt) {
    return <p className="notice tone-warning">Окно погрузки уже прошло. Сначала измените его, потом публикуйте груз.</p>;
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const expiresAt = fromLocalInput(until, zone);
    const end = expiresAt ? Date.parse(expiresAt) : NaN;
    const valid = end > Date.now() && end <= pickupEnd && end <= Date.now() + MAX_PUBLICATION_MS;
    setError(valid ? undefined : "Выберите время в будущем: не позже конца погрузки и не дальше 30 дней.");
    setFailure(undefined);
    if (!valid) return;

    setBusy(true);
    try {
      const response = readApiResponse(await api.POST("/api/v1/cargo/{id}/publish", {
        params: { path: { id: cargo.id }, header: { ...commandHeaders(commandKey({ etag, expiresAt })), "If-Match": etag } },
        body: { expiresAt },
      }));
      onChange({ cargo: response.data!, etag: response.etag! });
    } catch (problem) {
      if (fieldErrors(problem).length) setError("Сервер не принял этот срок. Проверьте окно погрузки.");
      else setFailure(await describeFailure(problem, cargo.id, onChange));
      setBusy(false);
    }
  }

  return <form className="form dialog-form" onSubmit={submit} noValidate>
    <FormField id="expiresAt" label="Показывать до" description={`Время погрузки: ${timeZoneLabel(zone)}`} error={error}>
      {props => <Input {...props} type="datetime-local" value={until} onChange={event => setUntil(event.target.value)} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>Опубликовать</Button>
  </form>;
}
