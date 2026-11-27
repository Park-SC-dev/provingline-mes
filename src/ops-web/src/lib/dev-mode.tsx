import { createContext, useContext, useEffect, useState } from 'react'

// "Developer view" shows the SQL behind a number. Operators never need it, so it is off by default and remembered per browser.
const Ctx = createContext<{ on: boolean; toggle: () => void }>({ on: false, toggle: () => {} })

export function DevModeProvider({ children }: { children: React.ReactNode }) {
  const [on, setOn] = useState(() => {
    try { return localStorage.getItem('pl.dev') === '1' } catch { return false }
  })
  useEffect(() => {
    try { localStorage.setItem('pl.dev', on ? '1' : '0') } catch { /* private mode: keep it in memory */ }
  }, [on])
  return <Ctx.Provider value={{ on, toggle: () => setOn(v => !v) }}>{children}</Ctx.Provider>
}

export const useDevMode = () => useContext(Ctx)
