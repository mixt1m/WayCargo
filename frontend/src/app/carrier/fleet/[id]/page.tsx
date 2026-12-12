import type { Metadata } from "next";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { VehicleView } from "@/features/fleet/vehicle-view";

export const metadata: Metadata = { title: "Автомобиль — WayCargo" };

export default async function VehiclePage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="carrier" section="fleet">
    <VehicleView id={(await params).id} />
  </WorkspaceShell>;
}
