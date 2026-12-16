import { api } from './api.js';

const isAppleMobile = /iPhone|iPad|iPod/.test(navigator.userAgent)
  || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
const isInstalled = matchMedia('(display-mode: standalone)').matches || navigator.standalone === true;

/** 'on', 'off', 'denied', 'needs-install' or 'unsupported' */
export async function pushState() {
  if (isAppleMobile && !isInstalled) return 'needs-install'; // iOS offers Web Push to Home Screen apps only
  if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) return 'unsupported';
  if (Notification.permission === 'denied') return 'denied';
  return Notification.permission === 'granted' && await currentSubscription() ? 'on' : 'off';
}

/** Has to be called from a click: browsers only ask for permission in response to one. */
export async function enablePush(vapidPublicKey) {
  if (await Notification.requestPermission() !== 'granted') return false;
  await subscribe(vapidPublicKey);
  return true;
}

/** Keeps the server in step with the browser, which may replace a subscription at any time. */
export async function refreshPush(vapidPublicKey) {
  if (await pushState() === 'on') await subscribe(vapidPublicKey);
}

export async function disablePush() {
  if (await pushState() !== 'on') return;
  const subscription = await currentSubscription();
  await api('POST', '/push-subscriptions/remove', { endpoint: subscription.endpoint });
  await subscription.unsubscribe();
}

async function currentSubscription() {
  const registration = await navigator.serviceWorker.ready;
  return registration.pushManager.getSubscription();
}

async function subscribe(vapidPublicKey) {
  const registration = await navigator.serviceWorker.ready;
  let subscription = await registration.pushManager.getSubscription();

  // A subscription is tied to the server key it was created with.
  if (subscription && toBase64Url(subscription.options.applicationServerKey) !== vapidPublicKey) {
    await subscription.unsubscribe();
    subscription = null;
  }
  try {
    subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: vapidPublicKey });
  } catch (error) {
    console.error(error);
    throw new Error(await explainFailure());
  }

  const { endpoint, keys } = subscription.toJSON();
  await api('PUT', '/push-subscriptions', { endpoint, p256dh: keys.p256dh, auth: keys.auth });
}

/** The browser's own message says what failed but not what to do about it. */
async function explainFailure() {
  return await navigator.brave?.isBrave()
    ? 'Brave blocks notifications by default. Turn on "Use Google services for push messaging" in brave://settings/privacy, quit Brave completely and try again.'
    : 'The browser could not register for notifications. Check your connection and try again.';
}

function toBase64Url(buffer) {
  return btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}
