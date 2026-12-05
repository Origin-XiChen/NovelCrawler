import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import { initSystemBars } from './lib/system-bars';
import './styles.css';

initSystemBars();

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
