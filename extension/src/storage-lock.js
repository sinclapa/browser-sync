// chrome.storage has no atomic update, only get and set. Bookmark events arrive in bursts (a
// multi-select delete fires one per item), and overlapping get-change-set sequences overwrite
// each other: ten simultaneous deletes left one in the queue. Everything that modifies a stored
// value goes through here so the sequences run one after another.
let tail = Promise.resolve();

export function withStorageLock(fn) {
  const result = tail.then(fn);
  tail = result.catch(() => {}); // a failure is the caller's to handle, not the next one's
  return result;
}
