import type { Metadata } from "next";
import { VerifyEmail } from "@/features/auth/verify-email";

export const metadata: Metadata = { title: "Подтверждение почты — WayCargo" };

export default function Page() {
  return <VerifyEmail />;
}
