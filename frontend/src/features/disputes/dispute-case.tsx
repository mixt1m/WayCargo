"use client";

import Link from "next/link";
import { useCallback } from "react";
import { ArrowLeft } from "lucide-react";
import { useDecision } from "@/api/use-decision";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { Button, Card, ErrorState, Spinner } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { orderTitle } from "@/features/orders/order-model";
import { OrderParties } from "@/features/orders/order-parties";
import { OrderTimeline } from "@/features/orders/order-timeline";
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
      <OrderParties view={order} shipper={shipper} driver={driver}>
        <div><dt>Заказ</dt><dd><Link href={`/admin/orders/${order.order.id}`}>Открыть</Link></dd></div>
      </OrderParties>
    </div>
  </>;
}
