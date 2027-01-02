import { createRoot } from 'react-dom/client'
import { App } from './App'
import { isPrivacyPage } from './pages'
import { PrivacyPage } from './PrivacyPage'
import './style.css'

createRoot(document.getElementById('root')!).render(isPrivacyPage(window.location.pathname) ? <PrivacyPage /> : <App />)
