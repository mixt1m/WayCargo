import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { TripEditor } from "@/features/trips/trip-form";

export const metadata: Metadata = { title: "Новый рейс — WayCargo" };

export default function TripPage() {
  return <WorkspaceShell workspace="carrier" section="trips">
    <PageHeader title="Новый рейс" /><TripEditor />
  </WorkspaceShell>;
}
