import { Link, useNavigate } from 'react-router-dom'
import { Moon, Sun } from 'lucide-react'
import { useAuth } from '@/context/AuthContext'
import { useTheme } from '@/lib/useTheme'
import { Button } from '@/components/ui/button'

export function Navbar() {
  const { user, logout } = useAuth()
  const { theme, toggle } = useTheme()
  const navigate = useNavigate()

  return (
    <header className="sticky top-0 z-10 border-b bg-background/80 backdrop-blur">
      <div className="mx-auto flex max-w-4xl items-center justify-between px-6 py-3">
        <div className="flex items-center gap-6">
          <Link to="/events" className="font-heading text-sm font-semibold tracking-tight">
            Ticketmaster Clone
          </Link>
          <nav className="flex items-center gap-4 text-sm text-muted-foreground">
            <Link to="/events" className="hover:text-foreground">
              Events
            </Link>
            <Link to="/bookings" className="hover:text-foreground">
              My Bookings
            </Link>
          </nav>
        </div>

        <div className="flex items-center gap-3 text-sm">
          <Button variant="ghost" size="icon-sm" onClick={toggle} aria-label="Toggle theme">
            {theme === 'dark' ? <Sun className="size-4" /> : <Moon className="size-4" />}
          </Button>

          {user ? (
            <>
              <span className="text-muted-foreground">{user.email}</span>
              <Button
                variant="outline"
                size="sm"
                onClick={() => {
                  logout()
                  navigate('/events')
                }}
              >
                Log out
              </Button>
            </>
          ) : (
            <Button size="sm" onClick={() => navigate('/auth')}>
              Log in
            </Button>
          )}
        </div>
      </div>
    </header>
  )
}
