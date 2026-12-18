// Embedded in the worker. A stale worker cannot claim a newer manifest version.
export const extensionVersion = '1.0.1';

export function refreshExtension(runtime, hash, consume) {
  const match = /^#([A-F0-9]{32})\?version=([0-9.]+)$/.exec(hash);
  if (!match || match[2] !== extensionVersion) return false;
  consume();
  runtime.reload();
  return true;
}
