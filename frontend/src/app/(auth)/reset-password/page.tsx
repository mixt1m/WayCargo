import type { Metadata } from "next";
import { ResetPasswordForm } from "@/features/auth/password-forms";

export const metadata: Metadata = { title: "Новый пароль — WayCargo" };

export default function Page() {
  return <ResetPasswordForm />;
}
