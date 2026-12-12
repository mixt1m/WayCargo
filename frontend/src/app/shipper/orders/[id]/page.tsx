import type { Metadata } from "next";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { OrderPage } from "@/features/orders/order-view";

export const metadata: Metadata = { title: "Заказ — WayCargo" };

export default async function Page({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="shipper" section="orders"><OrderPage id={(await params).id} side="shipper" /></WorkspaceShell>;
}
