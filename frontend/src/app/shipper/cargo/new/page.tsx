import type { Metadata } from "next";
import { PageHeader } from "@/components/layout/app-shell";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { CargoForm } from "@/features/cargo/cargo-form";

export const metadata: Metadata = { title: "Новый груз — WayCargo" };

export default function NewCargoPage() {
  return <WorkspaceShell workspace="shipper" section="cargo"><PageHeader title="Новый груз" /><CargoForm /></WorkspaceShell>;
}
