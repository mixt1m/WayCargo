"use client";

import { useCallback } from "react";
import { useResource } from "@/api/use-resource";
import { loadCargo } from "./matching-api";

export const useCargo = (id: string) => useResource(useCallback((signal: AbortSignal) => loadCargo(id, signal), [id]));
