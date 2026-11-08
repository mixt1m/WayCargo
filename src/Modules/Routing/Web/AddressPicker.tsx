import { useEffect, useRef, useState } from "react";
import { RoutingMap } from "./RoutingMap";
import type { GeocodeCandidate, Point, RoutingApi } from "./routing-api";

type Props = {
  api: RoutingApi;
  tileKey: string;
  center: Point;
  onConfirm: (candidate: GeocodeCandidate) => void;
};

export function AddressPicker({ api, tileKey, center, onConfirm }: Props) {
  const [text, setText] = useState("");
  const [candidates, setCandidates] = useState<GeocodeCandidate[]>([]);
  const [selected, setSelected] = useState<GeocodeCandidate>();
  const [pin, setPin] = useState<Point>();
  const [status, setStatus] = useState("");
  const current = useRef<AbortController>(null);
  const debounce = useRef<ReturnType<typeof setTimeout>>(null);

  function cancel() {
    current.current?.abort();
    if (debounce.current !== null) clearTimeout(debounce.current);
  }
  useEffect(() => () => {
    current.current?.abort();
    if (debounce.current !== null) clearTimeout(debounce.current);
  }, [api]);

  async function run<T>(request: (signal: AbortSignal) => Promise<T>, succeeded: (value: T) => void) {
    cancel();
    const controller = new AbortController();
    current.current = controller;
    setStatus("Поиск…");
    try {
      const result = await request(controller.signal);
      if (!controller.signal.aborted) {
        setStatus("");
        succeeded(result);
      }
    } catch (error) {
      if (!controller.signal.aborted) {
        setStatus(error instanceof Error && error.message === "QuotaExceeded"
          ? "Достигнут лимит поиска. Попробуйте позже." : "Поиск адреса недоступен.");
      }
    }
  }

  function showCandidates(found: GeocodeCandidate[]) {
    setCandidates(found);
    if (!found.length) setStatus("Адрес не найден. Уточните запрос или выберите точку на карте.");
  }

  function changeText(value: string) {
    cancel();
    setText(value);
    setSelected(undefined);
    setPin(undefined);
    setCandidates([]);
    setStatus("");
    if (value.trim().length >= 2) {
      debounce.current = setTimeout(() => {
        void run(signal => api.suggest(value, signal), showCandidates);
      }, 350);
    }
  }

  function selectCandidate(candidate: GeocodeCandidate) {
    cancel();
    setSelected(candidate);
    setPin(candidate.point);
    setCandidates([]);
    setStatus("");
  }

  function selectPin(point: Point) {
    setPin(point);
    setSelected(undefined);
    setCandidates([]);
    void run(signal => api.reverse(point, signal), found => {
      if (found) {
        setSelected({ ...found, point });
        setStatus("Проверьте ближайший адрес и положение отметки.");
      } else {
        setStatus("Рядом с отметкой не найден адрес в России.");
      }
    });
  }

  function searchAddress() {
    if (text.trim().length < 2) return;
    setSelected(undefined);
    setCandidates([]);
    void run(signal => api.search(text, signal), showCandidates);
  }

  return (
    <section>
      <div>
        <label>
          Адрес
          <input value={text} onChange={event => changeText(event.target.value)} maxLength={300}
            onKeyDown={event => {
              if (event.key === "Enter" && !event.nativeEvent.isComposing) {
                event.preventDefault();
                searchAddress();
              }
            }} />
        </label>
        <button type="button" disabled={text.trim().length < 2} onClick={searchAddress}>Найти адрес</button>
      </div>
      {candidates.length > 0 && <ul>
        {candidates.map((candidate, index) => (
          <li key={candidate.providerPlaceId ?? index}>
            <button type="button" onClick={() => selectCandidate(candidate)}>
              {candidate.label}
              {candidate.region && ` · ${candidate.region}`}
              {candidate.kind && ` · ${candidate.kind}`}
            </button>
          </li>
        ))}
      </ul>}
      <RoutingMap tileKey={tileKey} center={center} pin={pin} onPin={selectPin} />
      {status && <p role="status">{status}</p>}
      {selected && <>
        <p>{selected.label}{selected.region && ` · ${selected.region}`}</p>
        <p>Часовой пояс — {selected.timeZoneId ?? "не определён"}</p>
        <button type="button" onClick={() => onConfirm(selected)}>Подтвердить точку</button>
      </>}
    </section>
  );
}
