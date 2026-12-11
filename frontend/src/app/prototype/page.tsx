import { notFound } from "next/navigation";
import { Dashboard } from "@/features/carrier-overview/dashboard";

export const dynamic = "force-dynamic";

export default function PrototypePage() {
  if (process.env.NODE_ENV !== "development") notFound();

  return <Dashboard />;
}
