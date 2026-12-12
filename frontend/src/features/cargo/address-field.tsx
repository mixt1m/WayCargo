"use client";

import { useEffect, useRef, useState } from "react";
import { MapPin } from "lucide-react";
import { readApiResponse } from "@/api/client";
import { errorMessage } from "@/api/errors";
import type { components } from "@/api/generated/waycargo-v1";
import { FormField, Input, Select } from "@/components/ui/fields";
import { Button } from "@/components/ui/primitives";
import { timeZoneLabel, timeZones } from "@/lib/time-zones";
import { api } from "@/session/session";
import type { VisitForm } from "./cargo-model";

type Candidate = components["schemas"]["GeocodeCandidate"];

export function AddressField({ path, value, error, onChange }: {
  path: string; value: VisitForm; error?: string; onChange: (change: Partial<VisitForm>) => void;
}) {
  const [candidates, setCandidates] = useState<Candidate[]>([]);
  const [status, setStatus] = useState<string>();
  const [manual, setManual] = useState(false);
  const pending = useRef<{ timer: ReturnType<typeof setTimeout>; controller: AbortController }>(undefined);
  const placed = value.latitude !== "" && value.longitude !== "";
  const zones = timeZones.includes(value.timeZoneId) ? timeZones : [value.timeZoneId, ...timeZones];

  function cancel() {
    clearTimeout(pending.current?.timer);
    pending.current?.controller.abort();
  }
  useEffect(() => cancel, []);

  async function search(text: string, signal: AbortSignal) {
    setStatus("Ищем адрес…");
    try {
      const { data } = readApiResponse(await api.GET("/api/v1/geo/suggestions", { params: { query: { text } }, signal }));
      if (signal.aborted) return;
      setCandidates(data!);
      setStatus(data!.length ? undefined : "Адрес не найден. Уточните запрос или укажите координаты.");
    } catch (failure) {
      if (signal.aborted) return;
      setStatus(`Поиск адреса не сработал. ${errorMessage(failure)} Можно указать координаты вручную.`);
      setManual(true);
    }
  }

  function type(text: string) {
    cancel();
    setCandidates([]);
    setStatus(undefined);
    // A typed address no longer matches the chosen point; coordinates entered by hand stay.
    onChange(manual ? { address: text } : { address: text, latitude: "", longitude: "" });
    if (manual || text.trim().length < 3) return;
    const controller = new AbortController();
    pending.current = { controller, timer: setTimeout(() => void search(text.trim(), controller.signal), 350) };
  }

  function choose(candidate: Candidate) {
    cancel();
    setCandidates([]);
    setStatus(undefined);
    if (!candidate.timeZoneId) setManual(true);
    onChange({
      address: candidate.label, latitude: String(candidate.point.latitude), longitude: String(candidate.point.longitude),
      ...(candidate.timeZoneId && { timeZoneId: candidate.timeZoneId }),
    });
  }

  return <div className="address">
    <FormField id={`${path}.place.displayAddress`} label="Адрес" description="Полный адрес увидит только выбранный перевозчик" error={error}>
      {props => <Input {...props} value={value.address} maxLength={300} autoComplete="off" onChange={event => type(event.target.value)} />}
    </FormField>
    {candidates.length > 0 && <ul className="suggestions" aria-label="Найденные адреса">
      {candidates.map((candidate, index) => <li key={candidate.providerPlaceId ?? index}>
        <button type="button" onClick={() => choose(candidate)}>
          <MapPin size={16} aria-hidden /><span>{candidate.label}{candidate.region && <small>{candidate.region}</small>}</span>
        </button>
      </li>)}
    </ul>}
    <p role="status" className="muted text-small">{status
      ?? (placed && !manual ? `Точка ${value.latitude}, ${value.longitude} · время местное, ${timeZoneLabel(value.timeZoneId)}` : null)}</p>
    {manual ? <div className="form-row">
      <FormField id={`${path}.latitude`} label="Широта">
        {props => <Input {...props} value={value.latitude} inputMode="decimal" placeholder="55,7558" onChange={event => onChange({ latitude: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.longitude`} label="Долгота">
        {props => <Input {...props} value={value.longitude} inputMode="decimal" placeholder="37,6173" onChange={event => onChange({ longitude: event.target.value })} />}
      </FormField>
      <FormField id={`${path}.place.timeZoneId`} label="Часовой пояс">
        {props => <Select {...props} value={value.timeZoneId} onChange={event => onChange({ timeZoneId: event.target.value })}>
          {zones.map(zone => <option key={zone} value={zone}>{timeZoneLabel(zone)}</option>)}
        </Select>}
      </FormField>
    </div> : <Button variant="ghost" className="text-button" onClick={() => { cancel(); setCandidates([]); setStatus(undefined); setManual(true); }}>
      Указать координаты вручную</Button>}
  </div>;
}
