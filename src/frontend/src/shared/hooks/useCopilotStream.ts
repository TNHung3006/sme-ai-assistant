import { useCallback, useEffect, useRef, useState } from 'react';
import { getAccessToken, refreshAccessToken, translateApiError } from '../api/apiClient';
import type {
  AgentCitationsPayload,
  AgentDonePayload,
  AgentErrorPayload,
  AgentStatusPayload,
  AgentTokenPayload,
  ChartSpecPayload,
  ProposalPayload,
  TableAndSqlPayload,
} from '../api/types';

export interface CopilotStreamCallbacks {
  onStatus?: (payload: AgentStatusPayload) => void;
  onToken?: (payload: AgentTokenPayload) => void;
  onCitations?: (payload: AgentCitationsPayload) => void;
  onTableAndSql?: (payload: TableAndSqlPayload) => void;
  onChart?: (payload: ChartSpecPayload) => void;
  onProposal?: (payload: ProposalPayload) => void;
  onDone?: (payload: AgentDonePayload) => void;
  onError?: (payload: AgentErrorPayload) => void;
}

export interface StartCopilotStreamParams {
  sessionId: string;
  message: string;
}

interface ParsedSseBlock {
  eventType: string;
  data: string;
}

function parseSseBlock(rawBlock: string): ParsedSseBlock | null {
  const lines = rawBlock.split('\n');
  let eventType = 'message';
  const dataLines: string[] = [];

  for (const line of lines) {
    if (!line || line.startsWith(':')) {
      continue;
    }
    if (line.startsWith('event:')) {
      eventType = line.slice('event:'.length).trim();
    } else if (line.startsWith('data:')) {
      const value = line.slice('data:'.length);
      dataLines.push(value.startsWith(' ') ? value.slice(1) : value);
    }
  }

  if (dataLines.length === 0) {
    return null;
  }

  return {
    eventType,
    data: dataLines.join('\n'),
  };
}

async function readHttpErrorPayload(response: Response): Promise<AgentErrorPayload> {
  let code = `HTTP_${response.status}`;
  let message = response.statusText || 'Không thể kết nối tới trợ lý AI.';

  try {
    const text = await response.text();
    if (text) {
      const parsed = JSON.parse(text) as { code?: string; message?: string; title?: string };
      if (parsed.code) code = parsed.code;
      if (parsed.message) message = parsed.message;
      else if (parsed.title) message = parsed.title;
    }
  } catch {
    // Fallback to HTTP status text
  }

  return {
    code,
    message: translateApiError(code, message),
  };
}

/**
 * Authenticated fetch + ReadableStream SSE client for Copilot streaming chat turns.
 * Handles chunked frames, 401 token refresh retry before stream starts, and abort cancellation.
 */
export function useCopilotStream() {
  const [isStreaming, setIsStreaming] = useState(false);
  const [statusText, setStatusText] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const abortControllerRef = useRef<AbortController | null>(null);

  const stopStream = useCallback(() => {
    abortControllerRef.current?.abort();
    abortControllerRef.current = null;
    setIsStreaming(false);
    setStatusText(null);
  }, []);

  const resetError = useCallback(() => {
    setError(null);
  }, []);

  useEffect(() => {
    return () => {
      abortControllerRef.current?.abort();
    };
  }, []);

  const startStream = useCallback(
    async (params: StartCopilotStreamParams, callbacks: CopilotStreamCallbacks = {}) => {
      abortControllerRef.current?.abort();
      const controller = new AbortController();
      abortControllerRef.current = controller;

      setIsStreaming(true);
      setError(null);
      setStatusText('Đang kết nối trợ lý AI...');

      const url = `/api/v1/copilot/sessions/${params.sessionId}/messages/stream`;
      const executeStreamFetch = () => {
        const headers = new Headers({
          'Content-Type': 'application/json',
          Accept: 'text/event-stream',
        });
        const token = getAccessToken();
        if (token) {
          headers.set('Authorization', `Bearer ${token}`);
        }

        return fetch(url, {
          method: 'POST',
          headers,
          body: JSON.stringify({ message: params.message }),
          credentials: 'include',
          signal: controller.signal,
        });
      };

      const dispatchEvent = (block: ParsedSseBlock) => {
        let parsedPayload: unknown;
        try {
          parsedPayload = JSON.parse(block.data);
        } catch {
          const invalidErr: AgentErrorPayload = {
            code: 'INVALID_SSE_PAYLOAD',
            message: 'Dữ liệu phản hồi từ trợ lý AI không hợp lệ.',
          };
          setError(invalidErr.message);
          callbacks.onError?.(invalidErr);
          return;
        }

        switch (block.eventType) {
          case 'status': {
            const payload = parsedPayload as AgentStatusPayload;
            setStatusText(payload.message);
            callbacks.onStatus?.(payload);
            break;
          }
          case 'token': {
            const payload = parsedPayload as AgentTokenPayload;
            callbacks.onToken?.(payload);
            break;
          }
          case 'citations': {
            const payload = parsedPayload as AgentCitationsPayload;
            callbacks.onCitations?.(payload);
            break;
          }
          case 'table_and_sql': {
            const payload = parsedPayload as TableAndSqlPayload;
            callbacks.onTableAndSql?.(payload);
            break;
          }
          case 'chart': {
            const payload = parsedPayload as ChartSpecPayload;
            callbacks.onChart?.(payload);
            break;
          }
          case 'proposal': {
            const payload = parsedPayload as ProposalPayload;
            callbacks.onProposal?.(payload);
            break;
          }
          case 'done': {
            const payload = parsedPayload as AgentDonePayload;
            setStatusText(null);
            callbacks.onDone?.(payload);
            break;
          }
          case 'error': {
            const payload = parsedPayload as AgentErrorPayload;
            const translated = translateApiError(payload.code, payload.message);
            const normalized: AgentErrorPayload = {
              code: payload.code || 'STREAM_FAILED',
              message: translated,
            };
            setError(normalized.message);
            setStatusText(null);
            callbacks.onError?.(normalized);
            break;
          }
          default:
            break;
        }
      };

      try {
        let response = await executeStreamFetch();

        if (response.status === 401 && !controller.signal.aborted) {
          const refreshed = await refreshAccessToken();
          if (refreshed?.accessToken && !controller.signal.aborted) {
            response = await executeStreamFetch();
          }
        }

        if (!response.ok) {
          const errPayload = await readHttpErrorPayload(response);
          setError(errPayload.message);
          setStatusText(null);
          callbacks.onError?.(errPayload);
          return;
        }

        if (!response.body) {
          const emptyErr: AgentErrorPayload = {
            code: 'EMPTY_STREAM',
            message: 'Máy chủ không trả về luồng dữ liệu phản hồi.',
          };
          setError(emptyErr.message);
          setStatusText(null);
          callbacks.onError?.(emptyErr);
          return;
        }

        const reader = response.body.getReader();
        const decoder = new TextDecoder('utf-8');
        let buffer = '';

        while (true) {
          const { value, done } = await reader.read();
          if (done) {
            break;
          }

          buffer += decoder.decode(value, { stream: true }).replace(/\r\n/g, '\n');

          let boundaryIdx = buffer.indexOf('\n\n');
          while (boundaryIdx !== -1) {
            const rawBlock = buffer.slice(0, boundaryIdx);
            buffer = buffer.slice(boundaryIdx + 2);

            const parsed = parseSseBlock(rawBlock);
            if (parsed) {
              dispatchEvent(parsed);
            }
            boundaryIdx = buffer.indexOf('\n\n');
          }
        }

        buffer += decoder.decode().replace(/\r\n/g, '\n');
        const trailing = buffer.trim();
        if (trailing) {
          const parsed = parseSseBlock(trailing);
          if (parsed) {
            dispatchEvent(parsed);
          }
        }
      } catch (err) {
        if (err instanceof DOMException && err.name === 'AbortError') {
          return;
        }
        if (controller.signal.aborted) {
          return;
        }
        const netErr: AgentErrorPayload = {
          code: 'STREAM_CONNECTION_FAILED',
          message: 'Mất kết nối khi đang nhận phản hồi từ trợ lý AI. Vui lòng thử lại.',
        };
        setError(netErr.message);
        callbacks.onError?.(netErr);
      } finally {
        if (abortControllerRef.current === controller) {
          abortControllerRef.current = null;
        }
        setIsStreaming(false);
        setStatusText(null);
      }
    },
    [],
  );

  return {
    isStreaming,
    statusText,
    error,
    startStream,
    stopStream,
    resetError,
  };
}
