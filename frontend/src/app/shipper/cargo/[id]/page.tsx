import type { Metadata } from "next";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { CargoView } from "@/features/cargo/cargo-view";

export const metadata: Metadata = { title: "Груз — WayCargo" };

export default async function CargoPage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="shipper" section="cargo"><CargoView id={(await params).id} /></WorkspaceShell>;
}
