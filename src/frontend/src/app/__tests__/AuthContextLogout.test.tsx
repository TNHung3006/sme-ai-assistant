import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../AuthContext';
import { getAccessToken } from '../../shared/api/apiClient';

function LogoutHarness() {
  const { isLoading, isAuthenticated, user, logout } = useAuth();
  if (isLoading) {
    return <div>loading</div>;
  }
  return (
    <div>
      <span data-testid="auth-state">{isAuthenticated ? user?.email : 'anonymous'}</span>
      <button type="button" onClick={() => void logout()}>
        Đăng xuất
      </button>
    </div>
  );
}

describe('AuthContext logout', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('calls POST /api/v1/auth/logout with credentials include and clears local session state', async () => {
    const user = userEvent.setup();
    const authPayload = {
      accessToken: 'jwt-access-token',
      expiresAt: '2026-12-03T12:00:00Z',
      user: {
        id: 'user-1',
        email: 'owner@minhan.vn',
        fullName: 'Owner Minh An',
        systemRole: 'User',
      },
      tenantId: 'tenant-1',
      role: 'Owner',
      workspaces: [
        {
          tenantId: 'tenant-1',
          tenantName: 'Công ty TNHH Minh An',
          tenantSlug: 'minh-an',
          role: 'Owner',
        },
      ],
    };

    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input);
      if (url.endsWith('/api/v1/auth/refresh')) {
        return new Response(JSON.stringify(authPayload), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.endsWith('/api/v1/auth/logout')) {
        return new Response(null, { status: 204 });
      }
      return new Response('{}', { status: 404 });
    });

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    });

    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <LogoutHarness />
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText('owner@minhan.vn')).toBeInTheDocument();
    expect(getAccessToken()).toBe('jwt-access-token');

    await user.click(screen.getByRole('button', { name: 'Đăng xuất' }));

    await waitFor(() => {
      expect(screen.getByTestId('auth-state')).toHaveTextContent('anonymous');
    });

    expect(getAccessToken()).toBeNull();
    expect(fetchSpy).toHaveBeenCalledWith(
      '/api/v1/auth/logout',
      expect.objectContaining({
        method: 'POST',
        credentials: 'include',
      }),
    );
  });
});
