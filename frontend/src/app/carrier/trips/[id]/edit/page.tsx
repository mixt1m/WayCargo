import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { TripEditor } from "@/features/trips/trip-form";

export const metadata: Metadata = { title: "Изменение рейса — WayCargo" };

export default async function TripPage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="carrier" section="trips">
    <PageHeader title="Изменение рейса" /><TripEditor id={(await params).id} />
  </WorkspaceShell>;
}
