import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { Plus } from "lucide-react";
import { PageHeader } from "@/components/layout/app-shell";
import { isWorkspace, navigation } from "@/components/layout/navigation";
import { WorkspaceShell } from "@/components/layout/workspace-shell";
import { AdminOrderList } from "@/features/administration/admin-order-list";
import { AuditLog } from "@/features/administration/audit-log";
import { ReviewModeration } from "@/features/administration/review-moderation";
import { UserList } from "@/features/administration/user-list";
import { ShipperApplications } from "@/features/applications/cargo-applications";
import { MyApplications } from "@/features/applications/my-applications";
import { CargoList } from "@/features/cargo/cargo-list";
import { DisputeList } from "@/features/disputes/dispute-list";
import { DocumentReview } from "@/features/documents/document-review";
import { DocumentsView } from "@/features/documents/documents-view";
import { FleetList } from "@/features/fleet/fleet-list";
import { MatchingView } from "@/features/matching/matching-view";
import { NotificationsView } from "@/features/notifications/notifications-view";
import { OrderList } from "@/features/orders/order-list";
import { AdminOverview } from "@/features/overview/admin-overview";
import { CarrierOverview } from "@/features/overview/carrier-overview";
import { ShipperOverview } from "@/features/overview/shipper-overview";
import { ProfileForm } from "@/features/profile/profile-form";
import { OwnReviews } from "@/features/reviews/own-reviews";
import { TripList } from "@/features/trips/trip-list";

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
    <PageHeader title={found.label}>
      {found.id === "fleet" && <Link className="button primary" href="/carrier/fleet/new"><Plus size={18} aria-hidden />Добавить автомобиль</Link>}
    </PageHeader>
    {found.id === "profile" ? <div className="stack"><ProfileForm />{found.workspace === "carrier" && <OwnReviews />}</div>
      : found.id === "notifications" ? <NotificationsView workspace={found.workspace} />
      : found.id === "overview" ? (found.workspace === "carrier" ? <CarrierOverview /> : found.workspace === "shipper" ? <ShipperOverview /> : <AdminOverview />)
      : found.id === "cargo" ? <CargoList />
      : found.id === "fleet" ? <FleetList />
      : found.id === "trips" ? <TripList />
      : found.id === "matching" ? <MatchingView />
      : found.id === "applications" ? (found.workspace === "carrier" ? <MyApplications /> : <ShipperApplications />)
      : found.id === "orders" ? (found.workspace === "admin" ? <AdminOrderList /> : <OrderList side={found.workspace} />)
      : found.id === "documents" && found.workspace === "carrier" ? <DocumentsView />
      : found.id === "documents" ? <DocumentReview />
      : found.id === "disputes" ? <DisputeList />
      : found.id === "users" ? <UserList />
      : found.id === "reviews" ? <ReviewModeration />
      : <AuditLog />}
  </WorkspaceShell>;
}
