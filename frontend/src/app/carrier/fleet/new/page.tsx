import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { VehicleForm } from "@/features/fleet/vehicle-form";

export const metadata: Metadata = { title: "Новый автомобиль — WayCargo" };

export default function VehiclePage() {
  return <WorkspaceShell workspace="carrier" section="fleet">
    <PageHeader title="Новый автомобиль" /><VehicleForm />
  </WorkspaceShell>;
}
