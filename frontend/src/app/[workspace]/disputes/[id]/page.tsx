import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { isWorkspace } from "@/components/layout/navigation";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { DisputeCase } from "@/features/disputes/dispute-case";
import { DisputeRedirect } from "@/features/disputes/dispute-redirect";

export const metadata: Metadata = { title: "Спор — WayCargo" };

export default async function Page({ params }: { params: Promise<{ workspace: string; id: string }> }) {
  const { workspace, id } = await params;
  if (!isWorkspace(workspace)) notFound();
  return <WorkspaceShell workspace={workspace} section={workspace === "admin" ? "disputes" : "orders"}>
    {workspace === "admin" ? <DisputeCase id={id} /> : <DisputeRedirect id={id} side={workspace} />}
  </WorkspaceShell>;
}
