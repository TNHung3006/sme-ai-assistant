import React, { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import {
  apiClient,
  refreshAccessToken,
  registerAuthCallbacks,
  setAccessToken,
} from '../shared/api/apiClient';
import type {
  AcceptInvitationRequest,
  AuthResponse,
  ImportEntityType,
  LoginRequest,
  UserProfileDto,
  WorkspaceRole,
  WorkspaceSummaryDto,
} from '../shared/api/types';

export interface AuthState {
  isLoading: boolean;
  isAuthenticated: boolean;
  user: UserProfileDto | null;
  tenantId: string | null;
  role: WorkspaceRole | string | null;
  workspaces: WorkspaceSummaryDto[];
  isPlatformAdmin: boolean;
}

interface AuthContextValue extends AuthState {
  login: (payload: LoginRequest) => Promise<AuthResponse>;
  acceptInvitation: (payload: AcceptInvitationRequest) => Promise<AuthResponse>;
  switchTenant: (tenantId: string) => Promise<AuthResponse>;
  logout: () => Promise<void>;
  hasRole: (...roles: WorkspaceRole[]) => boolean;
  canImport: () => boolean;
  allowedImportEntityTypes: () => ImportEntityType[];
}

const AuthContext = createContext<AuthContextValue | null>(null);

export function AuthProvider({ children }: { children: React.ReactNode }) {
  const queryClient = useQueryClient();
  const [authData, setAuthData] = useState<AuthResponse | null>(null);
  const [isLoading, setIsLoading] = useState(true);

  const applySession = useCallback((auth: AuthResponse) => {
    setAccessToken(auth.accessToken);
    setAuthData(auth);
  }, []);

  const clearSession = useCallback(() => {
    setAccessToken(null);
    setAuthData(null);
    queryClient.clear();
  }, [queryClient]);

  useEffect(() => {
    registerAuthCallbacks({
      onRefreshed: applySession,
      onExpired: clearSession,
    });
  }, [applySession, clearSession]);

  useEffect(() => {
    let active = true;
    (async () => {
      try {
        const refreshed = await refreshAccessToken();
        if (active && refreshed) {
          applySession(refreshed);
        }
      } finally {
        if (active) {
          setIsLoading(false);
        }
      }
    })();

    return () => {
      active = false;
    };
  }, [applySession]);

  const login = useCallback(
    async (payload: LoginRequest) => {
      const response = await apiClient.post<AuthResponse>('/api/v1/auth/login', payload, {
        skipAuthRefresh: true,
      });
      queryClient.clear();
      applySession(response);
      return response;
    },
    [applySession, queryClient],
  );

  const acceptInvitation = useCallback(
    async (payload: AcceptInvitationRequest) => {
      const response = await apiClient.post<AuthResponse>('/api/v1/auth/accept-invitation', payload, {
        skipAuthRefresh: true,
      });
      queryClient.clear();
      applySession(response);
      return response;
    },
    [applySession, queryClient],
  );

  const switchTenant = useCallback(
    async (tenantId: string) => {
      const response = await apiClient.post<AuthResponse>('/api/v1/auth/switch-tenant', { tenantId });
      applySession(response);
      await queryClient.invalidateQueries();
      return response;
    },
    [applySession, queryClient],
  );

  const logout = useCallback(async () => {
    try {
      await fetch('/api/v1/auth/logout', {
        method: 'POST',
        credentials: 'include',
      });
    } catch {
      // Clear local session state even if network revocation fails.
    } finally {
      clearSession();
    }
  }, [clearSession]);

  const role = authData?.role ?? null;
  const isPlatformAdmin = authData?.user.systemRole === 'PlatformAdmin';

  const hasRole = useCallback(
    (...roles: WorkspaceRole[]) => {
      if (!role) return false;
      return roles.includes(role as WorkspaceRole);
    },
    [role],
  );

  const canImport = useCallback(
    () => hasRole('Owner', 'Accountant', 'WarehouseManager'),
    [hasRole],
  );

  const allowedImportEntityTypes = useCallback((): ImportEntityType[] => {
    if (role === 'Owner') return ['Products', 'Inventory', 'Orders', 'Invoices'];
    if (role === 'Accountant') return ['Orders', 'Invoices'];
    if (role === 'WarehouseManager') return ['Products', 'Inventory'];
    return [];
  }, [role]);

  const value = useMemo<AuthContextValue>(
    () => ({
      isLoading,
      isAuthenticated: Boolean(authData?.accessToken && authData.user),
      user: authData?.user ?? null,
      tenantId: authData?.tenantId ?? null,
      role,
      workspaces: authData?.workspaces ?? [],
      isPlatformAdmin,
      login,
      acceptInvitation,
      switchTenant,
      logout,
      hasRole,
      canImport,
      allowedImportEntityTypes,
    }),
    [
      isLoading,
      authData,
      role,
      isPlatformAdmin,
      login,
      acceptInvitation,
      switchTenant,
      logout,
      hasRole,
      canImport,
      allowedImportEntityTypes,
    ],
  );

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthContextValue {
  const ctx = useContext(AuthContext);
  if (!ctx) {
    throw new Error('useAuth must be used inside AuthProvider.');
  }
  return ctx;
}
