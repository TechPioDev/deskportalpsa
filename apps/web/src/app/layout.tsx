import type { Metadata, Viewport } from 'next';
import { Inter } from 'next/font/google';
import './globals.css';

// Self-hosted at build time by next/font: no request to Google at runtime, so it cannot be
// blocked by a CSP and cannot flash unstyled text on a slow network.
const sans = Inter({ subsets: ['latin'], display: 'swap', variable: '--font-sans-ui' });

export const metadata: Metadata = {
  title: 'PioManage',
  description: 'Multi-tenant PSA ticket portal',
  // Installable on a phone: the manifest is app/manifest.ts; iPhone reads its own icon and title.
  icons: { apple: '/icons/apple-touch-icon.png' },
  appleWebApp: { capable: true, title: 'Desk', statusBarStyle: 'default' },
};

export const viewport: Viewport = {
  themeColor: '#14532D',
};

export default function RootLayout({ children }: { children: React.ReactNode }) {
  return (
    <html lang="en" suppressHydrationWarning className={sans.variable}>
      <head>
        {/* Dark mode decided BEFORE the first paint. The toggle used to apply it after React had
            started, so every page in dark mode was painted light first and then switched: the
            whole page flashed, and anything with a colour transition (the menu's first tiles)
            faded from light to dark over a second or more, looking like blank squares. Same rule
            as the toggle: the saved choice, else the system setting. */}
        <script
          dangerouslySetInnerHTML={{
            __html: "try{var t=localStorage.getItem('desk-theme');if(t?t==='dark':window.matchMedia('(prefers-color-scheme: dark)').matches)document.documentElement.classList.add('dark')}catch(e){}",
          }}
        />
      </head>
      <body className="min-h-screen antialiased">{children}</body>
    </html>
  );
}
