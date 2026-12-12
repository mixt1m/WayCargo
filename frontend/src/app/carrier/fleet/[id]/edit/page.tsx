import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { VehicleEditor } from "@/features/fleet/vehicle-form";

export const metadata: Metadata = { title: "Изменение автомобиля — WayCargo" };

export default async function VehiclePage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="carrier" section="fleet">
    <PageHeader title="Изменение автомобиля" /><VehicleEditor id={(await params).id} />
  </WorkspaceShell>;
}
