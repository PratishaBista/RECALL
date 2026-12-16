// A classic script rather than a module, because module service workers are not supported everywhere.

const CACHE = 'shell-v2';
const SHELL = [
  '/', '/app.css', '/app.js', '/api.js', '/ui.js', '/push.js', '/today.js', '/library.js', '/settings.js', '/schedule.js',
  '/icons/icon.svg', '/manifest.webmanifest',
];

self.addEventListener('install', (event) => {
  event.waitUntil(caches.open(CACHE).then((cache) => cache.addAll(SHELL)));
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    for (const key of await caches.keys()) if (key !== CACHE) await caches.delete(key);
    await self.clients.claim();
  })());
});

// Network first: the cache only serves the interface while offline. API responses are never cached.
self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== location.origin || !SHELL.includes(url.pathname)) return;
  event.respondWith((async () => {
    const cache = await caches.open(CACHE);
    try {
      const response = await fetch(event.request);
      if (response.ok && !url.search) await cache.put(event.request, response.clone());
      return response;
    } catch (error) {
      const cached = await cache.match(url.pathname);
      if (cached) return cached;
      throw error;
    }
  })());
});

self.addEventListener('push', (event) => {
  const message = event.data?.json() ?? {};
  event.waitUntil(self.registration.showNotification(message.title ?? 'Recall', {
    body: message.body,
    tag: message.tag, // a repeated delivery replaces the notification instead of adding one
    icon: '/icons/icon-192.png',
    badge: '/icons/badge.png',
    data: { bookmarkId: message.bookmarkId, url: message.url },
    // Not every platform shows these; the app offers the same actions.
    actions: message.bookmarkId
      ? [{ action: 'revisited', title: 'Revisited' }, { action: 'postpone', title: 'Tomorrow' }]
      : [],
  }));
});

self.addEventListener('notificationclick', (event) => {
  const { bookmarkId, url } = event.notification.data ?? {};
  event.notification.close();
  if (event.action === 'revisited') event.waitUntil(act(`/api/items/${bookmarkId}/revisited`));
  else if (event.action === 'postpone') event.waitUntil(act(`/api/items/${bookmarkId}/postpone`, { days: 1 }));
  else event.waitUntil(self.clients.openWindow(/^https?:\/\//i.test(url ?? '') ? url : '/'));
});

async function act(path, body) {
  const response = await send('POST', path, body).catch(() => null);
  if (response?.ok) return;
  await self.registration.showNotification('That did not work', {
    body: response?.status === 401 ? 'Open Recall to sign in again.' : 'Open Recall to try again.',
    tag: 'action-failed',
    icon: '/icons/icon-192.png',
  });
}

// Fired when the browser replaces a subscription on its own.
self.addEventListener('pushsubscriptionchange', (event) => {
  event.waitUntil((async () => {
    let subscription = event.newSubscription;
    if (!subscription) {
      const overview = await (await fetch('/api/overview')).json();
      subscription = await self.registration.pushManager.subscribe({
        userVisibleOnly: true,
        applicationServerKey: overview.vapidPublicKey,
      });
    }
    const { endpoint, keys } = subscription.toJSON();
    await send('PUT', '/api/push-subscriptions', { endpoint, p256dh: keys.p256dh, auth: keys.auth });
  })());
});

function send(method, path, body) {
  return fetch(path, {
    method,
    headers: body ? { 'Content-Type': 'application/json' } : {},
    body: body ? JSON.stringify(body) : undefined,
  });
}
