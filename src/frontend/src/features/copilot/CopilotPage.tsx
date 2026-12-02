import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import {
  AlertCircle,
  Bot,
  Database,
  FileText,
  Loader2,
  Lock,
  MessageSquarePlus,
  Send,
  Sparkles,
  Square,
} from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  ChartSpecPayload,
  ChatMessageDto,
  ChatSessionDto,
  CitationDto,
  ProposalPayload,
  TableAndSqlPayload,
} from '../../shared/api/types';
import { DynamicChartCard } from '../../shared/components/DynamicChartCard';
import { PdfCitationDrawer } from '../../shared/components/PdfCitationDrawer';
import { useCopilotStream } from '../../shared/hooks/useCopilotStream';
import { formatDateTime, getRoleLabel } from '../../shared/utils/format';
import { ProposalPreviewCard } from './ProposalPreviewCard';
import { SqlVerificationPanel } from './SqlVerificationPanel';

interface StreamingTurnState {
  sessionId: string;
  userMessage: ChatMessageDto;
  assistantMessage: ChatMessageDto;
}

interface CompletedLocalTurn {
  userMessage: ChatMessageDto;
  assistantMessage: ChatMessageDto;
}

type VerificationTab = 'documents' | 'sql';

const REDACTED_LABEL = '[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]';

function renderMessageWithCitations(
  content: string,
  citations: CitationDto[],
  onOpenCitation: (citation: CitationDto) => void,
) {
  if (!content) {
    return null;
  }

  const parts = content.split(/(\[\d+\])/g);
  return parts.map((part, idx) => {
    const match = /^\[(\d+)\]$/.exec(part);
    if (!match) {
      return <React.Fragment key={idx}>{part}</React.Fragment>;
    }

    const citationIdx = Number.parseInt(match[1], 10) - 1;
    const citation = citations[citationIdx];
    if (!citation) {
      return <React.Fragment key={idx}>{part}</React.Fragment>;
    }

    return (
      <button
        key={`${idx}-${part}`}
        type="button"
        onClick={() => onOpenCitation(citation)}
        title={citation.isRedacted ? REDACTED_LABEL : `${citation.fileName} - Trang ${citation.pageNumber}`}
        className={`mx-0.5 inline-flex items-center rounded px-1.5 py-0.5 text-[11px] font-semibold transition ${
          citation.isRedacted
            ? 'bg-amber-100 text-amber-800 hover:bg-amber-200'
            : 'bg-brand-100 text-brand-700 hover:bg-brand-200'
        }`}
      >
        {part}
      </button>
    );
  });
}

/**
 * 3-panel AI Copilot Workspace with SSE streaming, dynamic ECharts, SQL verification,
 * HITL proposal cards, and live ACL-aware PDF citation drawer.
 */
export function CopilotPage() {
  const { tenantId, role, workspaces } = useAuth();
  const queryClient = useQueryClient();
  const activeWorkspace = workspaces.find((w) => w.tenantId === tenantId);

  const [activeSessionId, setActiveSessionId] = useState<string | null>(null);
  const [promptInput, setPromptInput] = useState('');
  const [creatingSession, setCreatingSession] = useState(false);
  const [localError, setLocalError] = useState<string | null>(null);
  const [activeTab, setActiveTab] = useState<VerificationTab>('documents');
  const [inspectedMessageId, setInspectedMessageId] = useState<string | null>(null);
  const [drawerCitation, setDrawerCitation] = useState<CitationDto | null>(null);

  const [streamingTurn, setStreamingTurn] = useState<StreamingTurnState | null>(null);
  const [completedLocalTurns, setCompletedLocalTurns] = useState<
    Record<string, CompletedLocalTurn[]>
  >({});

  const messagesEndRef = useRef<HTMLDivElement | null>(null);
  const streamingTurnRef = useRef<StreamingTurnState | null>(null);
  const streamRunIdRef = useRef(0);
  const prevTenantIdRef = useRef<string | null>(tenantId);

  const { isStreaming, statusText, error: streamError, startStream, stopStream, resetError } =
    useCopilotStream();

  const updateStreamingTurn = useCallback(
    (
      updater:
        | StreamingTurnState
        | null
        | ((prev: StreamingTurnState | null) => StreamingTurnState | null),
    ) => {
      const next =
        typeof updater === 'function' ? updater(streamingTurnRef.current) : updater;
      streamingTurnRef.current = next;
      setStreamingTurn(next);
    },
    [],
  );

  const finalizeOrClearStreamingTurn = useCallback(() => {
    const current = streamingTurnRef.current;
    if (
      current &&
      (current.assistantMessage.content ||
        current.assistantMessage.citations.length > 0 ||
        current.assistantMessage.tableAndSql ||
        current.assistantMessage.chartSpec ||
        current.assistantMessage.proposal)
    ) {
      setCompletedLocalTurns((prev) => ({
        ...prev,
        [current.sessionId]: [
          ...(prev[current.sessionId] ?? []),
          { userMessage: current.userMessage, assistantMessage: current.assistantMessage },
        ],
      }));
    }
    streamingTurnRef.current = null;
    setStreamingTurn(null);
  }, []);

  useEffect(() => {
    if (prevTenantIdRef.current === tenantId) {
      return;
    }
    prevTenantIdRef.current = tenantId;
    streamRunIdRef.current += 1;
    stopStream();
    streamingTurnRef.current = null;
    setStreamingTurn(null);
    setActiveSessionId(null);
    setInspectedMessageId(null);
    setCompletedLocalTurns({});
    setDrawerCitation(null);
    setLocalError(null);
    resetError();
  }, [tenantId, stopStream, resetError]);

  const sessionsQuery = useQuery({
    queryKey: ['copilot-sessions', tenantId],
    queryFn: () => apiClient.get<ChatSessionDto[]>('/api/v1/copilot/sessions'),
    enabled: Boolean(tenantId),
  });

  const sessions = sessionsQuery.data ?? [];

  useEffect(() => {
    if (sessionsQuery.isLoading || !sessionsQuery.isSuccess) {
      return;
    }
    if (sessions.length === 0) {
      if (activeSessionId !== null) {
        setActiveSessionId(null);
      }
      return;
    }
    if (!activeSessionId || !sessions.some((s) => s.id === activeSessionId)) {
      setActiveSessionId(sessions[0].id);
    }
  }, [activeSessionId, sessions, sessionsQuery.isLoading, sessionsQuery.isSuccess]);

  const messagesQuery = useQuery({
    queryKey: ['copilot-messages', activeSessionId],
    queryFn: () =>
      apiClient.get<ChatMessageDto[]>(`/api/v1/copilot/sessions/${activeSessionId}/messages`),
    enabled: Boolean(activeSessionId),
  });

  const displayedMessages = useMemo(() => {
    if (!activeSessionId) {
      return [];
    }

    const serverMsgs = messagesQuery.data ?? [];
    const serverIds = new Set(serverMsgs.map((m) => m.id));
    const localExtras = (completedLocalTurns[activeSessionId] ?? [])
      .filter((turn) => !serverIds.has(turn.assistantMessage.id))
      .flatMap((turn) => [turn.userMessage, turn.assistantMessage]);

    const combined = [...serverMsgs, ...localExtras];
    if (streamingTurn && streamingTurn.sessionId === activeSessionId) {
      combined.push(streamingTurn.userMessage, streamingTurn.assistantMessage);
    }
    return combined;
  }, [activeSessionId, messagesQuery.data, completedLocalTurns, streamingTurn]);

  const inspectedMessage = useMemo(() => {
    const assistantMessages = displayedMessages.filter((m) => m.role === 'assistant');
    if (inspectedMessageId) {
      const matched = assistantMessages.find((m) => m.id === inspectedMessageId);
      if (matched) {
        return matched;
      }
    }

    for (let i = assistantMessages.length - 1; i >= 0; i--) {
      const msg = assistantMessages[i];
      if (msg.citations.length > 0 || msg.tableAndSql) {
        return msg;
      }
    }

    return assistantMessages[assistantMessages.length - 1] ?? null;
  }, [displayedMessages, inspectedMessageId]);

  useEffect(() => {
    messagesEndRef.current?.scrollIntoView?.({ behavior: 'smooth' });
  }, [displayedMessages.length, streamingTurn?.assistantMessage.content]);

  const handleCreateSession = async () => {
    if (creatingSession || isStreaming) return;
    setLocalError(null);
    resetError();
    setCreatingSession(true);
    try {
      const created = await apiClient.post<ChatSessionDto>('/api/v1/copilot/sessions', {});
      queryClient.setQueryData<ChatSessionDto[]>(['copilot-sessions', tenantId], (prev = []) => [
        created,
        ...prev.filter((s) => s.id !== created.id),
      ]);
      setActiveSessionId(created.id);
      setInspectedMessageId(null);
    } catch (err) {
      setLocalError(err instanceof ApiError ? err.message : 'Không thể tạo cuộc trò chuyện mới.');
    } finally {
      setCreatingSession(false);
    }
  };

  const handleSelectSession = (sessionId: string) => {
    if (isStreaming || streamingTurnRef.current) {
      streamRunIdRef.current += 1;
      stopStream();
      finalizeOrClearStreamingTurn();
    }
    setLocalError(null);
    resetError();
    setActiveSessionId(sessionId);
    setInspectedMessageId(null);
  };

  const handleStopStream = () => {
    streamRunIdRef.current += 1;
    stopStream();
    finalizeOrClearStreamingTurn();
  };

  const handleSendMessage = async (e?: React.FormEvent) => {
    e?.preventDefault();
    const trimmed = promptInput.trim();
    if (!trimmed || isStreaming) {
      return;
    }

    setLocalError(null);
    resetError();

    let targetSessionId = activeSessionId;
    if (!targetSessionId) {
      try {
        setCreatingSession(true);
        const created = await apiClient.post<ChatSessionDto>('/api/v1/copilot/sessions', {});
        queryClient.setQueryData<ChatSessionDto[]>(['copilot-sessions', tenantId], (prev = []) => [
          created,
          ...prev.filter((s) => s.id !== created.id),
        ]);
        targetSessionId = created.id;
        setActiveSessionId(created.id);
      } catch (err) {
        setLocalError(err instanceof ApiError ? err.message : 'Không thể khởi tạo phiên trò chuyện.');
        return;
      } finally {
        setCreatingSession(false);
      }
    }

    const runId = ++streamRunIdRef.current;
    const nowIso = new Date().toISOString();
    const tempUserId = `temp-user-${Date.now()}`;
    const tempAssistantId = `temp-assistant-${Date.now()}`;

    const initialUserMsg: ChatMessageDto = {
      id: tempUserId,
      sessionId: targetSessionId,
      role: 'user',
      content: trimmed,
      citations: [],
      tableAndSql: null,
      chartSpec: null,
      proposal: null,
      toolCallsCount: 0,
      createdAt: nowIso,
    };

    const initialAssistantMsg: ChatMessageDto = {
      id: tempAssistantId,
      sessionId: targetSessionId,
      role: 'assistant',
      content: '',
      citations: [],
      tableAndSql: null,
      chartSpec: null,
      proposal: null,
      toolCallsCount: 0,
      createdAt: nowIso,
    };

    let accumulatedContent = '';
    let accumulatedCitations: CitationDto[] = [];
    let accumulatedSql: TableAndSqlPayload | null = null;
    let accumulatedChart: ChartSpecPayload | null = null;
    let accumulatedProposal: ProposalPayload | null = null;

    setPromptInput('');
    setInspectedMessageId(tempAssistantId);
    updateStreamingTurn({
      sessionId: targetSessionId,
      userMessage: initialUserMsg,
      assistantMessage: initialAssistantMsg,
    });

    const syncStreamingAssistant = () => {
      if (streamRunIdRef.current !== runId) return;
      updateStreamingTurn((prev) => {
        if (!prev || prev.sessionId !== targetSessionId) return prev;
        return {
          ...prev,
          assistantMessage: {
            ...prev.assistantMessage,
            content: accumulatedContent,
            citations: accumulatedCitations,
            tableAndSql: accumulatedSql,
            chartSpec: accumulatedChart,
            proposal: accumulatedProposal,
          },
        };
      });
    };

    await startStream(
      { sessionId: targetSessionId, message: trimmed },
      {
        onToken: ({ text }) => {
          if (streamRunIdRef.current !== runId) return;
          accumulatedContent += text;
          syncStreamingAssistant();
        },
        onCitations: ({ citations }) => {
          if (streamRunIdRef.current !== runId) return;
          accumulatedCitations = citations;
          syncStreamingAssistant();
        },
        onTableAndSql: (payload) => {
          if (streamRunIdRef.current !== runId) return;
          accumulatedSql = payload;
          syncStreamingAssistant();
        },
        onChart: (payload) => {
          if (streamRunIdRef.current !== runId) return;
          accumulatedChart = payload;
          syncStreamingAssistant();
        },
        onProposal: (payload) => {
          if (streamRunIdRef.current !== runId) return;
          accumulatedProposal = payload;
          syncStreamingAssistant();
        },
        onDone: ({ messageId }) => {
          if (streamRunIdRef.current !== runId) return;
          const finalizedAssistant: ChatMessageDto = {
            ...initialAssistantMsg,
            id: messageId || tempAssistantId,
            content: accumulatedContent,
            citations: accumulatedCitations,
            tableAndSql: accumulatedSql,
            chartSpec: accumulatedChart,
            proposal: accumulatedProposal,
          };

          setCompletedLocalTurns((prev) => ({
            ...prev,
            [targetSessionId!]: [
              ...(prev[targetSessionId!] ?? []),
              { userMessage: initialUserMsg, assistantMessage: finalizedAssistant },
            ],
          }));
          updateStreamingTurn(null);
          setInspectedMessageId(finalizedAssistant.id);
          void queryClient.invalidateQueries({ queryKey: ['copilot-sessions', tenantId] });
          void queryClient.invalidateQueries({ queryKey: ['copilot-messages', targetSessionId] });
        },
        onError: () => {
          if (streamRunIdRef.current !== runId) return;
          if (
            accumulatedContent ||
            accumulatedSql ||
            accumulatedChart ||
            accumulatedProposal ||
            accumulatedCitations.length > 0
          ) {
            setCompletedLocalTurns((prev) => ({
              ...prev,
              [targetSessionId!]: [
                ...(prev[targetSessionId!] ?? []),
                {
                  userMessage: initialUserMsg,
                  assistantMessage: {
                    ...initialAssistantMsg,
                    content: accumulatedContent,
                    citations: accumulatedCitations,
                    tableAndSql: accumulatedSql,
                    chartSpec: accumulatedChart,
                    proposal: accumulatedProposal,
                  },
                },
              ],
            }));
          }
          updateStreamingTurn(null);
        },
      },
    );
  };

  const handlePromptKeyDown = (e: React.KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      void handleSendMessage();
    }
  };

  const activeSession = sessions.find((s) => s.id === activeSessionId);
  const combinedError = localError || streamError;
  const inspectedCitations = inspectedMessage?.citations ?? [];
  const inspectedSql = inspectedMessage?.tableAndSql ?? null;

  return (
    <div className="flex h-[calc(100vh-8.5rem)] min-h-[540px] flex-col gap-4 lg:flex-row">
      {/* Left Column: Session History */}
      <aside className="flex w-full shrink-0 flex-col rounded-xl border border-slate-200 bg-white lg:w-64">
        <div className="border-b border-slate-200 p-3">
          <button
            type="button"
            disabled={creatingSession || isStreaming}
            onClick={handleCreateSession}
            className="flex w-full items-center justify-center gap-2 rounded-lg bg-brand-600 px-3 py-2 text-sm font-semibold text-white transition hover:bg-brand-700 disabled:cursor-not-allowed disabled:opacity-60"
          >
            <MessageSquarePlus className="h-4 w-4" />
            <span>+ Chat mới</span>
          </button>
        </div>

        <div className="flex-1 overflow-y-auto p-2">
          <div className="px-2 pb-1.5 text-[11px] font-semibold uppercase tracking-wider text-slate-400">
            Lịch sử hội thoại
          </div>

          {sessionsQuery.isLoading ? (
            <div className="flex items-center justify-center py-8 text-xs text-slate-500">
              Đang tải phiên trò chuyện...
            </div>
          ) : sessions.length === 0 ? (
            <div className="rounded-lg border border-dashed border-slate-200 p-4 text-center text-xs text-slate-500">
              Chưa có cuộc trò chuyện nào. Nhấn &ldquo;+ Chat mới&rdquo; hoặc đặt câu hỏi ngay.
            </div>
          ) : (
            <ul className="space-y-1">
              {sessions.map((session) => {
                const isActive = session.id === activeSessionId;
                return (
                  <li key={session.id}>
                    <button
                      type="button"
                      onClick={() => handleSelectSession(session.id)}
                      className={`w-full rounded-lg px-3 py-2 text-left transition ${
                        isActive
                          ? 'bg-brand-50 text-brand-700'
                          : 'text-slate-700 hover:bg-slate-100'
                      }`}
                    >
                      <div className="truncate text-xs font-semibold">{session.title}</div>
                      <div className="mt-0.5 text-[11px] text-slate-400">
                        {formatDateTime(session.lastMessageAt)}
                      </div>
                    </button>
                  </li>
                );
              })}
            </ul>
          )}
        </div>
      </aside>

      {/* Center Column: Streaming Chat Workspace */}
      <section className="flex min-w-0 flex-1 flex-col rounded-xl border border-slate-200 bg-white">
        <header className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-200 px-5 py-3">
          <div className="flex items-center gap-2.5 min-w-0">
            <div className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg bg-brand-50 text-brand-600">
              <Bot className="h-4 w-4" />
            </div>
            <div className="min-w-0">
              <h1 className="truncate text-sm font-bold text-slate-900">
                {activeSession?.title ?? 'Trợ lý AI Copilot'}
              </h1>
              <p className="truncate text-xs text-slate-500">
                {activeWorkspace?.tenantName ?? 'Workspace'} — Vai trò:{' '}
                <span className="font-semibold text-brand-700">{getRoleLabel(role)}</span>
              </p>
            </div>
          </div>

          {isStreaming && statusText && (
            <div
              role="status"
              className="inline-flex items-center gap-1.5 rounded-full bg-brand-50 px-3 py-1 text-xs font-medium text-brand-700"
            >
              <Loader2 className="h-3.5 w-3.5 animate-spin" />
              <span>{statusText}</span>
            </div>
          )}
        </header>

        <div className="flex-1 space-y-4 overflow-y-auto p-5">
          {messagesQuery.isLoading && activeSessionId ? (
            <div className="flex h-full items-center justify-center text-sm text-slate-500">
              Đang tải nội dung hội thoại...
            </div>
          ) : displayedMessages.length === 0 ? (
            <div className="flex h-full flex-col items-center justify-center text-center">
              <div className="flex h-12 w-12 items-center justify-center rounded-2xl bg-brand-50 text-brand-600">
                <Sparkles className="h-6 w-6" />
              </div>
              <h2 className="mt-3 text-base font-bold text-slate-900">
                Trợ lý Quản trị &amp; Tự động hóa Nghiệp vụ SME
              </h2>
              <p className="mt-1 max-w-md text-xs leading-relaxed text-slate-500">
                Hỏi về doanh thu, tồn kho, công nợ, điều khoản hợp đồng nội bộ hoặc yêu cầu đề xuất
                phiếu mua hàng — mọi số liệu đều có SQL và trích dẫn tài liệu kiểm chứng.
              </p>
            </div>
          ) : (
            displayedMessages.map((msg) => {
              const isUser = msg.role === 'user';
              if (isUser) {
                return (
                  <div key={msg.id} className="flex justify-end">
                    <div className="max-w-[82%] rounded-2xl rounded-tr-sm bg-brand-600 px-4 py-2.5 text-sm text-white shadow-sm">
                      <p className="whitespace-pre-wrap leading-relaxed">{msg.content}</p>
                    </div>
                  </div>
                );
              }

              const hasArtifacts = msg.citations.length > 0 || Boolean(msg.tableAndSql);
              const isInspected = inspectedMessage?.id === msg.id;

              return (
                <div key={msg.id} className="flex justify-start">
                  <div className="w-full max-w-[92%] space-y-3">
                    <div
                      className={`rounded-2xl rounded-tl-sm border px-4 py-3 text-sm text-slate-800 shadow-sm ${
                        isInspected
                          ? 'border-brand-200 bg-slate-50/70'
                          : 'border-slate-200 bg-white'
                      }`}
                    >
                      {msg.content ? (
                        <div className="whitespace-pre-wrap leading-relaxed">
                          {renderMessageWithCitations(
                            msg.content,
                            msg.citations,
                            setDrawerCitation,
                          )}
                        </div>
                      ) : (
                        <span className="text-xs italic text-slate-400">Đang tổng hợp phản hồi...</span>
                      )}

                      {hasArtifacts && (
                        <div className="mt-2.5 flex flex-wrap items-center gap-2 border-t border-slate-100 pt-2">
                          <button
                            type="button"
                            onClick={() => setInspectedMessageId(msg.id)}
                            className="text-[11px] font-semibold text-brand-700 hover:underline"
                          >
                            {isInspected ? 'Đang hiển thị nguồn & SQL' : 'Xem nguồn & SQL'}
                          </button>
                        </div>
                      )}
                    </div>

                    {msg.chartSpec && <DynamicChartCard spec={msg.chartSpec} />}
                    {msg.proposal && <ProposalPreviewCard proposal={msg.proposal} />}
                  </div>
                </div>
              );
            })
          )}
          <div ref={messagesEndRef} />
        </div>

        {combinedError && (
          <div
            role="alert"
            className="mx-4 mb-2 flex items-start justify-between gap-2 rounded-xl border border-red-200 bg-red-50 px-4 py-2.5 text-xs text-red-700"
          >
            <div className="flex items-start gap-2">
              <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
              <span>{combinedError}</span>
            </div>
            <button
              type="button"
              onClick={() => {
                setLocalError(null);
                resetError();
              }}
              className="font-semibold text-red-800 hover:underline"
            >
              Đóng
            </button>
          </div>
        )}

        <form onSubmit={handleSendMessage} className="border-t border-slate-200 p-3">
          <div className="flex items-end gap-2">
            <textarea
              rows={2}
              value={promptInput}
              onChange={(e) => setPromptInput(e.target.value)}
              onKeyDown={handlePromptKeyDown}
              placeholder="Đặt câu hỏi cho Trợ lý AI (ví dụ: Doanh thu theo tháng, tồn kho thấp, điều khoản hợp đồng)..."
              disabled={isStreaming}
              className="flex-1 resize-none rounded-xl border border-slate-300 bg-slate-50 px-3.5 py-2.5 text-sm text-slate-900 placeholder:text-slate-400 focus:border-brand-500 focus:bg-white focus:outline-none disabled:opacity-60"
            />
            {isStreaming ? (
              <button
                type="button"
                onClick={handleStopStream}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl bg-slate-800 px-4 text-sm font-semibold text-white hover:bg-slate-900"
              >
                <Square className="h-3.5 w-3.5 fill-current" />
                <span>Dừng</span>
              </button>
            ) : (
              <button
                type="submit"
                disabled={!promptInput.trim() || creatingSession}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl bg-brand-600 px-4 text-sm font-semibold text-white transition hover:bg-brand-700 disabled:cursor-not-allowed disabled:opacity-50"
              >
                <Send className="h-4 w-4" />
                <span>Gửi</span>
              </button>
            )}
          </div>
        </form>
      </section>

      {/* Right Panel: Nguồn & Kiểm chứng */}
      <aside
        data-testid="verification-panel"
        className="flex w-full shrink-0 flex-col rounded-xl border border-slate-200 bg-white lg:w-96"
      >
        <header className="border-b border-slate-200 px-4 py-3">
          <h2 className="text-sm font-bold text-slate-900">Nguồn &amp; Kiểm chứng</h2>
          <div role="tablist" aria-label="Kiểm chứng nguồn dữ liệu" className="mt-2.5 flex gap-1.5">
            <button
              type="button"
              role="tab"
              aria-selected={activeTab === 'documents'}
              onClick={() => setActiveTab('documents')}
              className={`flex flex-1 items-center justify-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-semibold transition ${
                activeTab === 'documents'
                  ? 'bg-brand-50 text-brand-700'
                  : 'text-slate-600 hover:bg-slate-100'
              }`}
            >
              <FileText className="h-3.5 w-3.5" />
              <span>Tài liệu</span>
              {inspectedCitations.length > 0 && (
                <span className="rounded-full bg-brand-100 px-1.5 py-0.5 text-[10px] text-brand-700">
                  {inspectedCitations.length}
                </span>
              )}
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={activeTab === 'sql'}
              onClick={() => setActiveTab('sql')}
              className={`flex flex-1 items-center justify-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-semibold transition ${
                activeTab === 'sql'
                  ? 'bg-brand-50 text-brand-700'
                  : 'text-slate-600 hover:bg-slate-100'
              }`}
            >
              <Database className="h-3.5 w-3.5" />
              <span>SQL</span>
            </button>
          </div>
        </header>

        <div className="flex-1 overflow-y-auto p-4">
          {activeTab === 'documents' ? (
            inspectedCitations.length === 0 ? (
              <div className="rounded-xl border border-dashed border-slate-200 bg-slate-50 p-6 text-center text-xs text-slate-500">
                <FileText className="mx-auto mb-2 h-6 w-6 text-slate-400" />
                Chưa có tài liệu trích dẫn nào cho lượt trả lời này.
              </div>
            ) : (
              <div className="space-y-2.5">
                {inspectedCitations.map((citation, idx) => (
                  <button
                    key={`${citation.documentId}-${citation.pageNumber}-${idx}`}
                    type="button"
                    onClick={() => setDrawerCitation(citation)}
                    className={`w-full rounded-xl border p-3 text-left transition ${
                      citation.isRedacted
                        ? 'border-amber-200 bg-amber-50/70 hover:bg-amber-50'
                        : 'border-slate-200 bg-white hover:border-brand-300 hover:bg-brand-50/30'
                    }`}
                  >
                    <div className="flex items-center justify-between gap-2">
                      <span className="inline-flex items-center gap-1.5 truncate text-xs font-bold text-slate-900">
                        <span className="rounded bg-slate-100 px-1.5 py-0.5 text-[10px] font-bold text-slate-700">
                          {idx + 1}
                        </span>
                        <span className="truncate">{citation.fileName}</span>
                      </span>
                      <span className="shrink-0 rounded-full bg-brand-50 px-2 py-0.5 text-[11px] font-semibold text-brand-700">
                        Trang {citation.pageNumber > 0 ? citation.pageNumber : 1}
                      </span>
                    </div>

                    {citation.sectionTitle && (
                      <div className="mt-1 truncate text-[11px] font-medium text-slate-500">
                        {citation.sectionTitle}
                      </div>
                    )}

                    {citation.isRedacted ? (
                      <div className="mt-2 flex items-center gap-1.5 text-xs font-medium text-amber-800">
                        <Lock className="h-3.5 w-3.5 shrink-0" />
                        <span>{REDACTED_LABEL}</span>
                      </div>
                    ) : (
                      <p className="mt-2 line-clamp-3 text-xs leading-relaxed text-slate-600">
                        {citation.excerpt}
                      </p>
                    )}
                  </button>
                ))}
              </div>
            )
          ) : (
            <SqlVerificationPanel tableAndSql={inspectedSql} />
          )}
        </div>
      </aside>

      <PdfCitationDrawer
        open={Boolean(drawerCitation)}
        documentId={drawerCitation?.documentId ?? null}
        fileName={drawerCitation?.fileName ?? ''}
        pageNumber={drawerCitation?.pageNumber ?? 1}
        sectionTitle={drawerCitation?.sectionTitle}
        excerpt={drawerCitation?.excerpt ?? ''}
        downloadUrl={drawerCitation?.downloadUrl}
        isRedacted={Boolean(drawerCitation?.isRedacted)}
        onClose={() => setDrawerCitation(null)}
      />
    </div>
  );
}
