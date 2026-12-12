"use client";

import { useRouter } from "next/navigation";
import { useCallback } from "react";
import { useResource } from "@/api/use-resource";
import { Button, Card, ErrorState, Spinner } from "@/components/ui/primitives";
import type { Side } from "@/features/orders/order-model";
import { loadDispute } from "./dispute-api";

// A notification names only the dispute. Its participants see it on the page of the order.
export function DisputeRedirect({ id, side }: { id: string; side: Side }) {
  const router = useRouter();
  const { failure, reload } = useResource(useCallback(async (signal: AbortSignal) => {
    const { orderId } = await loadDispute(id, signal);
    if (!signal.aborted) router.replace(`/${side}/orders/${orderId}`);
  }, [id, side, router]));
  return <Card className="panel">{failure
    ? <ErrorState title="Спор не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState> : <Spinner />}</Card>;
}
