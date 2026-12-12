import type { Metadata } from "next";
import { RegisterForm } from "@/features/auth/register-form";

export const metadata: Metadata = { title: "Регистрация — WayCargo" };

export default function Page() {
  return <RegisterForm />;
}
