import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import { formatBytes, formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";

type Schemas = components["schemas"];
export type DocumentDetails = Schemas["DocumentDetails"];
export type DocumentPurpose = Schemas["DocumentPurpose"];
export type AdmissionPurpose = Extract<DocumentPurpose, "DriverLicense" | "VehicleDocument">;

export const purposes: Record<DocumentPurpose, string> = {
  DriverLicense: "Водительское удостоверение", VehicleDocument: "Документ на машину",
  DeliveryEvidence: "Подтверждение доставки", DisputeEvidence: "Файл к спору",
};
const states: Record<Schemas["DocumentState"], { label: string; tone: Tone }> = {
  Pending: { label: "На проверке", tone: "warning" },
  Approved: { label: "Одобрен", tone: "success" },
  Rejected: { label: "Отклонён", tone: "danger" },
  Available: { label: "Загружен", tone: "neutral" },
};
const formats: Record<Schemas["FileFormat"], string> = { Pdf: "PDF", Jpeg: "JPEG", Png: "PNG" };

export const documentStatus = (document: DocumentDetails | undefined): { label: string; tone: Tone } =>
  !document ? { label: "Не загружен", tone: "neutral" } : document.current ? states[document.state] : { label: "Заменён", tone: "neutral" };

export const documentFile = ({ format, sizeBytes, createdAt }: Pick<DocumentDetails, "format" | "sizeBytes" | "createdAt">) =>
  `${formats[format]}, ${formatBytes(sizeBytes)} · загружен ${formatDateTime(createdAt, defaultTimeZone)} МСК`;

// Only the latest file of a driver or a vehicle counts, earlier ones stay in the history.
export const currentDocument = (documents: readonly DocumentDetails[], purpose: AdmissionPurpose, subjectId: string) =>
  documents.find(item => item.current && item.purpose === purpose && item.subjectId === subjectId);
