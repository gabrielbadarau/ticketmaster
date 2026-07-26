import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { decodeJwt } from '@/lib/jwt'

const STORAGE_KEY = 'ticketmaster.auth'

interface AuthUser {
  token: string
  userId: string
  email: string
  expiresAt: number
}

interface AuthContextValue {
  user: AuthUser | null
  login: (token: string) => void
  logout: () => void
}

const AuthContext = createContext<AuthContextValue | undefined>(undefined)

function fromToken(token: string): AuthUser | null {
  try {
    const claims = decodeJwt(token)
    if (claims.exp * 1000 < Date.now()) return null
    return { token, userId: claims.sub, email: claims.email, expiresAt: claims.exp * 1000 }
  } catch {
    return null
  }
}

export function AuthProvider({ children }: { children: ReactNode }) {
  const [user, setUser] = useState<AuthUser | null>(() => {
    const stored = localStorage.getItem(STORAGE_KEY)
    return stored ? fromToken(stored) : null
  })

  // A 1-hour token can genuinely expire mid-session (this is a learning
  // project poking at real Auth Service internals, not a production app) --
  // check periodically rather than only at login time, so a stale token
  // doesn't linger silently until the next page reload.
  useEffect(() => {
    const interval = setInterval(() => {
      setUser((current) => {
        if (!current) return current
        return current.expiresAt < Date.now() ? null : current
      })
    }, 30_000)
    return () => clearInterval(interval)
  }, [])

  const login = (token: string) => {
    const decoded = fromToken(token)
    if (!decoded) return
    localStorage.setItem(STORAGE_KEY, token)
    setUser(decoded)
  }

  const logout = () => {
    localStorage.removeItem(STORAGE_KEY)
    setUser(null)
  }

  return <AuthContext.Provider value={{ user, login, logout }}>{children}</AuthContext.Provider>
}

export function useAuth() {
  const ctx = useContext(AuthContext)
  if (!ctx) throw new Error('useAuth must be used within an AuthProvider')
  return ctx
}
