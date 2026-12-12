import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { CargoEditor } from "@/features/cargo/cargo-form";

export const metadata: Metadata = { title: "Изменение груза — WayCargo" };

export default async function EditCargoPage({ params }: { params: Promise<{ id: string }> }) {
  return <WorkspaceShell workspace="shipper" section="cargo">
    <PageHeader title="Изменение груза" /><CargoEditor id={(await params).id} />
  </WorkspaceShell>;
}
