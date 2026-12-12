import { workspaces, type Workspace } from "@/components/layout/navigation";
import type { components } from "@/api/generated/waycargo-v1";

type Role = components["schemas"]["BusinessRole"];

const roleOf: Record<Workspace, Role> = { carrier: "Driver", shipper: "Shipper", admin: "Administrator" };

export function allowedWorkspaces(roles: readonly Role[]) {
  return workspaces.filter(item => roles.includes(roleOf[item.value]));
}

export function homePath(roles: readonly Role[]): string {
  return `/${allowedWorkspaces(roles)[0]?.value ?? "carrier"}/overview`;
}

// Only a path of this application: an absolute or protocol-relative address would be an open redirect.
export function safeReturnPath(value: string | null | undefined): string | undefined {
  return value && /^\/[a-z]/.test(value) && !/[\\\s]/.test(value) ? value : undefined;
}
