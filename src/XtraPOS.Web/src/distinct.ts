export function distinctBy<T>(items: readonly T[] | undefined, key: (item: T) => string): T[] {
  const seen = new Set<string>();
  const result: T[] = [];
  for (const item of items ?? []) {
    const id = key(item).trim().toLocaleLowerCase();
    if (!id || seen.has(id)) continue;
    result.push(item);
    seen.add(id);
  }
  return result;
}

/** قائمة الفروع بأسماء غير مكررة: الفرع الحالي أولاً، فيبقى هو عند تكرار اسمه. */
export function distinctBranches<T>(items: readonly T[] | undefined, name: (item: T) => string, isCurrent: (item: T) => boolean): T[] {
  const ordered = [...(items ?? [])].sort((a, b) => Number(isCurrent(b)) - Number(isCurrent(a)));
  return distinctBy(ordered, name);
}
