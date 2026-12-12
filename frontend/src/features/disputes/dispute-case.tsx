"use client";

import Link from "next/link";
import { useCallback } from "react";
import { ArrowLeft } from "lucide-react";
import { useDecision } from "@/api/use-decision";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { Button, Card, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { DownloadButton } from "@/features/documents/download-button";
import { orderStates, orderTitle } from "@/features/orders/order-model";
import { OrderTimeline } from "@/features/orders/order-timeline";
import { formatRubles } from "@/lib/format";
import { loadCase, resolveDispute, type LoadedCase } from "./dispute-api";
import { DisputeDetails } from "./dispute-details";

const messages = {
  StateConflict: "Спор уже решён. Показаны новые данные.",
  PreconditionFailed: "Спор изменился. Показаны новые данные.",
  StaleVersion: "Заказ изменился во время решения. Показаны новые данные, повторите.",
};

export function DisputeCase({ id }: { id: string }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadCase(id, signal), [id]));
  const decision = useDecision(reload, messages);
  return <><Link className="back-link" href="/admin/disputes"><ArrowLeft size={16} aria-hidden />Споры</Link>
    {decision.notice && <p className="notice tone-warning table-note" role="alert">{decision.notice}</p>}
    {failure ? <Card><ErrorState title="Спор не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>
      : !data ? <Card className="panel"><Spinner /></Card>
      : <CaseDetails data={data} decision={decision} reload={reload} />}</>;
}

function CaseDetails({ data: { dispute, shipper, driver, order, history }, decision, reload }: {
  data: LoadedCase; decision: ReturnType<typeof useDecision>; reload: () => void;
}) {
  const { label, tone } = orderStates[order.order.state];
  return <>
    <PageHeader title={`Спор: ${orderTitle(order)}`} />
    <div className="cargo-layout">
      <div className="stack">
        <Card className="panel"><h2>Что случилось</h2>
          <DisputeDetails dispute={dispute} author={dispute.openedBy === dispute.shipperId ? "Открыл отправитель" : "Открыл перевозчик"} /></Card>
        {!dispute.resolvedAt && <Card className="panel"><h2>Решение</h2>
          <p className="muted text-small">Решение увидят обе стороны, изменить его нельзя. После него заказ снова можно завершить: примет отправитель или через 72 часа после доставки закроет система.</p>
          <ReasonForm label="Что решили" emptyMessage="Напишите решение" submitLabel="Решить спор" busy={decision.busy} failure={decision.failureOf(dispute)}
            onSubmit={text => void decision.decide(dispute, `resolve:${text}`, key => resolveDispute(dispute, text, key)).then(done => { if (done) reload(); })} />
        </Card>}
        <OrderTimeline history={history} />
      </div>
      <Card className="panel summary">
        <StatusBadge tone={tone}>{label}</StatusBadge>
        <p className="price">{formatRubles(order.price)}</p>
        <dl className="details">
          <Contact title="Отправитель" contact={shipper} /><Contact title="Перевозчик" contact={driver} />
        </dl>
        {order.evidenceId ? <DownloadButton id={order.evidenceId} label="Подтверждение доставки" className="matching-link" />
          : <p className="muted text-small">Подтверждения доставки пока нет.</p>}
      </Card>
    </div>
  </>;
}

function Contact({ title, contact }: { title: string; contact: LoadedCase["driver"] }) {
  return <div><dt>{title}</dt><dd>{contact?.displayName ?? "—"}
    <small>{contact?.phone ? <a href={`tel:${contact.phone.replace(/[^+\d]/g, "")}`}>{contact.phone}</a> : "телефон не указан"}</small></dd></div>;
}
