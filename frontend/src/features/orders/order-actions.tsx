"use client";

import Link from "next/link";
import { useRef, useState, type FormEvent } from "react";
import { HttpError } from "@/api/client";
import { useCommandKey } from "@/api/use-command-key";
import { FormField, Input } from "@/components/ui/fields";
import { ConfirmDialog, Dialog } from "@/components/ui/interactive";
import { Button, Card } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { acceptedFiles, fileError, fileHint, fileRefusal, uploadDocument } from "@/features/documents/document-api";
import { tripFailure } from "@/features/trips/trip-api";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { moveOrder, type LoadedOrder, type OrderCommand } from "./order-api";
import { orderStop, type Side } from "./order-model";

const AUTO_CLOSE_MS = 72 * 3_600_000;
const messages = {
  StateConflict: "Сейчас это действие недоступно: заказ, рейс или груз изменились. Показаны новые данные.",
  StaleVersion: "Заказ, рейс или машина изменились. Показаны новые данные, проверьте их и повторите.",
  PreconditionFailed: "Заказ изменился. Показаны новые данные, проверьте их и повторите.",
  InvalidInput: "Сервер не принял данные. Проверьте их и повторите.",
  Forbidden: "Недостаточно прав для этого действия.",
};
const cancelMessages = {
  ...messages, ProviderUnavailable: "Отмена меняет маршрут рейса, а сервис маршрутов недоступен. Заказ остаётся в силе, повторите позже.",
};

export function OrderActions({ loaded: { view, etag, trip }, side, refresh }: { loaded: LoadedOrder; side: Side; refresh: () => Promise<void> }) {
  const { order, deliveredAt, hasOpenDispute } = view;
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();

  async function run(work: () => Promise<void>, overrides: Record<string, string> = messages) {
    setBusy(true);
    setFailure(undefined);
    try {
      await work();
      await refresh();
    } catch (error) {
      if (error instanceof HttpError && (error.status === 409 || error.status === 412)) await refresh();
      setFailure(fileRefusal(error) ?? tripFailure(error, overrides));
    }
    setBusy(false);
  }
  const send = (command: OrderCommand) => moveOrder(order.id, command, etag, commandKey({ command, etag }));

  const kind = order.state === "Confirmed" ? "Pickup" : order.state === "InTransit" ? "Delivery" : undefined;
  const stop = trip && kind && orderStop(trip, order.id, kind);
  if (order.state === "Closed" || order.state === "Cancelled") return failure && <p className="notice tone-danger" role="alert">{failure}</p>;

  return <Card className="panel">
    <h2>Что дальше</h2>
    {failure && <p className="notice tone-danger table-note" role="alert">{failure}</p>}
    {side === "shipper" && order.state === "Confirmed" && <p>Перевозчик отметит погрузку, когда заберёт груз. До погрузки заказ можно отменить.</p>}
    {side === "shipper" && (order.state === "Loaded" || order.state === "InTransit") && <p>Груз у перевозчика. После выгрузки он приложит подтверждение доставки.</p>}
    {side === "carrier" && order.state === "Loaded" && <p>Отметьте выезд, когда тронетесь с места погрузки.</p>}
    {side === "carrier" && kind && !stop?.reachable && <p>{trip?.state === "Planned" ? "Чтобы отметить погрузку, начните рейс."
      : `Отметить ${kind === "Pickup" ? "погрузку" : "выгрузку"} можно, когда пройдены все остановки рейса перед ней.`}{" "}
      <Link href={`/carrier/trips/${order.tripId}`}>Открыть рейс</Link></p>}
    {order.state === "Delivered" && deliveredAt && <p>{hasOpenDispute ? "Заказ закроется после решения спора."
      : `${side === "carrier" ? "Ждём, когда отправитель примет груз." : "Проверьте груз и примите его."} Если спора не будет, заказ закроется сам ${
        formatDateTime(new Date(Date.parse(deliveredAt) + AUTO_CLOSE_MS).toISOString(), defaultTimeZone)} МСК.`}</p>}

    <div className="row-actions order-actions">
      {side === "carrier" && kind === "Pickup" && stop?.reachable && <ConfirmDialog closeOnConfirm trigger={<Button loading={busy}>Груз погружен</Button>}
        title="Груз погружен?" description="После этого заказ нельзя отменить." confirmLabel="Погружен"
        onConfirm={() => void run(() => send({ action: "loaded", stopId: stop.id }))} />}
      {side === "carrier" && order.state === "Loaded" && <Button loading={busy} onClick={() => void run(() => send({ action: "in-transit" }))}>Выехал с грузом</Button>}
      {side === "carrier" && kind === "Delivery" && stop?.reachable && <DeliveryForm orderId={order.id} busy={busy}
        onSubmit={upload => void run(async () => send({ action: "delivered", stopId: stop.id, evidenceId: await upload() }))} />}
      {side === "shipper" && order.state === "Delivered" && !hasOpenDispute && <ConfirmDialog closeOnConfirm trigger={<Button loading={busy}>Принять груз</Button>}
        title="Принять груз?" description="Заказ завершится. После этого открыть спор нельзя." confirmLabel="Принять"
        onConfirm={() => void run(() => send({ action: "close" }))} />}
      {order.state === "Confirmed" && <Dialog trigger={<Button variant="secondary" disabled={busy}>Отменить заказ</Button>} title="Отменить заказ?"
        description="Вторая сторона увидит причину. Груз вернётся в поиск, если срок публикации не закончился.">
        <ReasonForm busy={busy} failure={failure} submitLabel="Отменить заказ" onSubmit={reason => void run(() => send({ action: "cancel", reason }), cancelMessages)} />
      </Dialog>}
    </div>
  </Card>;
}

function DeliveryForm({ orderId, busy, onSubmit }: { orderId: string; busy: boolean; onSubmit: (upload: () => Promise<string>) => void }) {
  const commandKey = useCommandKey();
  const [file, setFile] = useState<File>();
  const [error, setError] = useState<string>();
  // A stored file is not sent again when only the second step failed.
  const stored = useRef<{ file: File; id: string }>(undefined);

  async function upload(chosen: File) {
    if (stored.current?.file !== chosen) {
      stored.current = { file: chosen, id: await uploadDocument("DeliveryEvidence", orderId, chosen, commandKey([chosen.name, chosen.size, chosen.lastModified])) };
    }
    return stored.current.id;
  }
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const problem = fileError(file);
    setError(problem);
    if (file && !problem) onSubmit(() => upload(file));
  }
  return <form className="form" onSubmit={submit} noValidate>
    <FormField id="evidence" label="Фото или документ о вручении" description={fileHint} error={error}>
      {props => <Input {...props} type="file" accept={acceptedFiles} onChange={event => { setFile(event.target.files?.[0]); setError(undefined); }} />}
    </FormField>
    <Button type="submit" loading={busy}>Груз доставлен</Button>
  </form>;
}
