"use client";

import Link from "next/link";
import { useCallback } from "react";
import { ArrowLeft } from "lucide-react";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { Button, Card, ErrorState, Spinner } from "@/components/ui/primitives";
import { DisputeStatus } from "@/features/disputes/dispute-details";
import { orderTitle } from "@/features/orders/order-model";
import { OrderParties } from "@/features/orders/order-parties";
import { OrderTimeline } from "@/features/orders/order-timeline";
import { adminTime, loadAdminOrder } from "./administration-api";

export function AdminOrderPage({ id }: { id: string }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadAdminOrder(id, signal), [id]));
  return <><Link className="back-link" href="/admin/orders"><ArrowLeft size={16} aria-hidden />Заказы</Link>
    {failure ? <Card><ErrorState title="Заказ не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>
      : !data ? <Card className="panel"><Spinner /></Card>
      : <>
        <PageHeader title={orderTitle(data.order)} />
        <div className="cargo-layout">
          <div className="stack">
            {data.disputes.length > 0 && <Card className="panel"><h2>Споры</h2>{data.disputes.map(dispute =>
              <div key={dispute.id} className="dispute">
                <div className="document-title"><Link className="row-link dispute-reason" href={`/admin/disputes/${dispute.id}`}>{dispute.reason}</Link><DisputeStatus dispute={dispute} /></div>
                <p className="muted text-small">{adminTime(dispute.openedAt)}</p>
              </div>)}</Card>}
            <OrderTimeline history={data.history} />
          </div>
          <OrderParties view={data.order} shipper={data.shipper} driver={data.driver} />
        </div>
      </>}</>;
}
