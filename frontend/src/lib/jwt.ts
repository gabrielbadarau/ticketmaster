// Minimal, dependency-free decode of a JWT's payload -- we only need to read
// the sub/email claims client-side to show who's logged in. This does NOT
// verify the signature (the browser has no way to, and shouldn't need to --
// every backend call still carries the raw token, and Booking Service is the
// one that actually validates it against Auth Service's public key).
export interface JwtClaims {
  sub: string
  email: string
  exp: number
}

export function decodeJwt(token: string): JwtClaims {
  const payload = token.split('.')[1]
  const base64 = payload.replace(/-/g, '+').replace(/_/g, '/')
  const json = decodeURIComponent(
    atob(base64)
      .split('')
      .map((c) => `%${c.charCodeAt(0).toString(16).padStart(2, '0')}`)
      .join(''),
  )
  return JSON.parse(json)
}
