import { RouterProvider, createMemoryHistory, createRootRoute, createRoute, createRouter } from '@tanstack/react-router'
import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'

import { AuthContext, type AuthState } from '@/features/auth/auth-context'

import { Layout } from './Layout'

const signedOut: AuthState = {
  user: null,
  isAuthenticated: false,
  isLoading: false,
  buyerId: null,
  login: () => Promise.resolve(),
  logout: () => Promise.resolve(),
}

function renderAt(path: string) {
  const rootRoute = createRootRoute({ component: Layout })
  const page = (pagePath: string) =>
    createRoute({ getParentRoute: () => rootRoute, path: pagePath, component: () => <h1>Page</h1> })
  const router = createRouter({
    routeTree: rootRoute.addChildren([page('/'), page('/cart'), page('/orders')]),
    history: createMemoryHistory({ initialEntries: [path] }),
  })
  render(
    <AuthContext value={signedOut}>
      <RouterProvider router={router} />
    </AuthContext>,
  )
}

describe('Layout', () => {
  it.each(['/', '/cart', '/orders'])('says on %s that the shop is only a demo', async (path) => {
    renderAt(path)

    expect(await screen.findByRole('heading', { name: 'Page' })).toBeInTheDocument()
    expect(
      screen.getByText('This is a demo with fake data. No real orders are placed or shipped, and no money changes hands.'),
    ).toBeInTheDocument()
  })
})
