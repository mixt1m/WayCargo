import type { Metadata } from "next";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { TripView } from "@/features/trips/trip-view";

export const metadata: Metadata = { title: "Рейс — WayCargo" };

export default async function TripPage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="carrier" section="trips">
    <TripView id={(await params).id} />
  </WorkspaceShell>;
}
