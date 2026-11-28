import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'

export function NotFound() {
  const { t } = useTranslation()
  return <main className="main"><div className="empty">{t('app.notFound')} <Link to="/">{t('app.backToDashboard')}</Link></div></main>
}
