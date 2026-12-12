import type { Metadata } from "next";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { AdminOrderPage } from "@/features/administration/admin-order";

export const metadata: Metadata = { title: "Заказ — WayCargo" };

export default async function Page({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <WorkspaceShell workspace="admin" section="orders"><AdminOrderPage id={id} /></WorkspaceShell>;
}
