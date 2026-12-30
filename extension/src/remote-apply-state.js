// Applying a host command makes the browser fire the same chrome.bookmarks.* events as a user
// edit. Those echoes must not go back to the host as new changes, but the user may be editing at
// the same time, so each echo is recognised individually. A single "applying" flag would also
// swallow the user's own edits, deletions included, for as long as a batch took.

// How long an echo may trail the call that caused it. Also bounds how long an expectation
// lingers when the browser fires nothing because the call changed nothing.
const ECHO_GRACE_MS = 1000;

const expected = new Set();
const createdIds = new Set();
let creating = null;

/// Runs a chrome.bookmarks call that will echo as an event of `type` on `id`. `details` narrows
/// the match: { parentId } for a move, { title, url } for a change.
export async function applyExpecting(type, id, details, call) {
  const entry = { type, id, details };
  expected.add(entry);
  try {
    const result = await call();
    setTimeout(() => expected.delete(entry), ECHO_GRACE_MS);
    return result;
  } catch (err) {
    expected.delete(entry); // nothing happened, so nothing will echo
    throw err;
  }
}

/// True if this event is the echo of a command being applied; each expectation matches once.
export function isEcho(type, id, details = {}) {
  for (const entry of expected) {
    if (entry.type !== type || entry.id !== id) continue;
    if (Object.entries(entry.details).some(([key, value]) => details[key] !== value)) continue;
    expected.delete(entry);
    return true;
  }
  return false;
}

/// Creates are different: the ID isn't known until the call returns, which may be after the event.
export async function applyCreate(call) {
  let finished;
  creating = new Promise((resolve) => (finished = resolve));
  try {
    const node = await call();
    createdIds.add(node.id);
    setTimeout(() => createdIds.delete(node.id), ECHO_GRACE_MS);
    return node;
  } finally {
    creating = null;
    finished();
  }
}

export async function isCreateEcho(id) {
  if (creating) await creating;
  return createdIds.delete(id);
}
