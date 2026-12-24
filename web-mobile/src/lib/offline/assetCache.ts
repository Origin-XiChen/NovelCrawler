export const assetUrls = new Map<string, string>();
export const pageUrls = new Map<string, string>();

export function clearAssets(bookId?: string): void {
  for (const cache of [assetUrls, pageUrls]) {
    for (const [key, url] of cache) {
      if (bookId !== undefined && !key.startsWith(`${bookId}::`)) continue;
      URL.revokeObjectURL(url);
      cache.delete(key);
    }
  }
}
