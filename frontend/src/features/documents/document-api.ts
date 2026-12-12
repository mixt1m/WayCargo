import { commandHeaders, readAllPages, readApiResponse } from "@/api/client";
import { errorCode } from "@/api/errors";
import { api } from "@/session/session";
import type { DocumentDetails, DocumentPurpose } from "./document-model";

export const acceptedFiles = ".pdf,.jpg,.jpeg,.png";
export const fileHint = "PDF, JPEG или PNG, до 10 МБ (10 000 000 байт).";

export function fileError(file: File | undefined): string | undefined {
  if (!file) return "Выберите файл.";
  if (!/\.(pdf|jpe?g|png)$/i.test(file.name)) return "Подходят только PDF, JPEG и PNG.";
  if (!file.size) return "Файл пустой.";
  return file.size > 10_000_000 ? "Файл больше 10 МБ." : undefined;
}

// Newest first, with the files of orders among them.
export const loadDocuments = (signal?: AbortSignal): Promise<DocumentDetails[]> => readAllPages(async cursor =>
  readApiResponse(await api.GET("/api/v1/documents/mine", { params: { query: { cursor, limit: 100 } }, signal })).data!);

export async function uploadDocument(purpose: DocumentPurpose, subjectId: string, file: File, key: string): Promise<string> {
  const { data } = readApiResponse(await api.POST("/api/v1/documents", {
    params: { header: commandHeaders(key) },
    // The schema describes a binary field as a string.
    body: { purpose, subjectId, file: file as unknown as string },
    bodySerializer: body => {
      const form = new FormData();
      Object.entries(body).forEach(([name, value]) => form.append(name, value));
      return form;
    },
  }));
  return data!.id;
}

const refusals: Record<string, string> = {
  UnsupportedMediaType: "Содержимое файла не похоже на PDF, JPEG или PNG.",
  PayloadTooLarge: "Файл больше 10 МБ.",
};
export const fileRefusal = (error: unknown): string | undefined => refusals[errorCode(error) ?? ""];

// The link works for a few minutes, so it is requested on demand and never stored.
export const documentLink = async (id: string): Promise<string> =>
  readApiResponse(await api.GET("/api/v1/documents/{id}/download-url", { params: { path: { id } } })).data!.url;
