import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { PageHeader } from "@/components/layout/app-shell";
import { isWorkspace, navigation } from "@/components/layout/navigation";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { Card, EmptyState } from "@/components/ui/primitives";
import { CargoList } from "@/features/cargo/cargo-list";
import { AccountOverview } from "@/features/profile/account-overview";
import { ProfileForm } from "@/features/profile/profile-form";

type Props = { params: Promise<{ workspace: string; section: string }> };

async function find({ params }: Props) {
  const { workspace, section } = await params;
  if (!isWorkspace(workspace)) return undefined;
  const item = navigation[workspace].find(entry => entry.id === section);
  return item && { workspace, id: item.id, label: item.label };
}

export async function generateMetadata(props: Props): Promise<Metadata> {
  const found = await find(props);
  return { title: found ? `${found.label} — WayCargo` : "WayCargo" };
}

export default async function SectionPage(props: Props) {
  const found = await find(props);
  if (!found) notFound();

  return <WorkspaceShell workspace={found.workspace} section={found.id}>
    <PageHeader title={found.label} />
    {found.id === "profile" ? <ProfileForm />
      : found.id === "overview" ? <AccountOverview workspace={found.workspace} />
      : found.id === "cargo" ? <CargoList />
      : <Card><EmptyState title="Раздел в разработке"><p>Он появится в одном из следующих обновлений.</p></EmptyState></Card>}
  </WorkspaceShell>;
}
