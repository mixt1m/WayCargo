"use client";

import { useCallback, useRef, useState } from "react";
import { createCommandKey, HttpError } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { Dialog } from "@/components/ui/interactive";
import { Button, Card, Spinner } from "@/components/ui/primitives";
import { fileRefusal, uploadDocument } from "@/features/documents/document-api";
import type { Order, Side } from "@/features/orders/order-model";
import { loadOrderDisputes, openDispute } from "./dispute-api";
import { DisputeDetails } from "./dispute-details";
import { DisputeForm } from "./dispute-form";

const messages: Record<string, string> = {
  StateConflict: "Спор сейчас открыть нельзя: он уже открыт или заказ завершён. Показаны новые данные.",
  PreconditionFailed: "Заказ изменился. Показаны новые данные, проверьте их и повторите.",
};

// A dispute is possible from the loading until the order is closed. The card of a closed order only shows the past ones.
export function OrderDisputes({ view, etag, side, refresh }: { view: Order; etag: string; side: Side; refresh: () => Promise<void> }) {
  const { order, hasOpenDispute } = view;
  // Opening and resolving change the version of the order, so the list is read again with it.
  const source = `${order.id} ${order.version}`;
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadOrderDisputes(source.split(" ")[0], signal), [source]));
  const commandKey = useCommandKey();
  const uploaded = useRef(new Map<File, { key: string; id?: string }>());
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string>();
  const canOpen = !hasOpenDispute && (order.state === "Loaded" || order.state === "InTransit" || order.state === "Delivered");

  // A stored file is not sent again when a later step failed.
  async function upload(file: File): Promise<string> {
    const entry = uploaded.current.get(file) ?? { key: createCommandKey() };
    uploaded.current.set(file, entry);
    entry.id ??= await uploadDocument("DisputeEvidence", order.id, file, entry.key);
    return entry.id;
  }
  async function open(reason: string, files: File[]) {
    setBusy(true);
    setProblem(undefined);
    try {
      const ids: string[] = [];
      for (const file of files) ids.push(await upload(file));
      await openDispute(order.id, reason, ids, etag, commandKey([reason, ids, etag]));
      await refresh();
    } catch (error) {
      if (error instanceof HttpError && (error.status === 409 || error.status === 412)) await refresh();
      setProblem(fileRefusal(error) ?? messages[errorCode(error) ?? ""] ?? errorMessage(error));
    }
    setBusy(false);
  }

  if (!canOpen && data && !data.length) return null;
  return <Card className="panel"><h2>Споры</h2>
    {problem && !canOpen && <p className="notice tone-warning" role="alert">{problem}</p>}
    {failure ? <p className="notice tone-danger" role="alert">Споры не загрузились. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>
      : !data ? <Spinner />
      : data.map(dispute => <DisputeDetails key={dispute.id} dispute={dispute}
        author={(dispute.openedBy === order.shipperId) === (side === "shipper") ? "Вы открыли спор" : side === "shipper" ? "Спор открыл перевозчик" : "Спор открыл отправитель"} />)}
    {canOpen && <>
      <p className="muted text-small table-note">Если с грузом что-то не так, опишите проблему. Спор рассмотрит администратор, до его решения заказ не закроется.</p>
      <Dialog trigger={<Button variant="secondary">Открыть спор</Button>} title="Открыть спор"
        description="Описание и файлы увидят вторая сторона и администратор. Дополнить спор потом нельзя.">
        <DisputeForm busy={busy} failure={problem} onSubmit={(reason, files) => void open(reason, files)} />
      </Dialog>
    </>}
  </Card>;
}
