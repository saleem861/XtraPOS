const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function savedMembershipIdentity(value: string | null | undefined, subject?: string | null): string {
  const text = (value ?? "").trim();
  if (!text || guidPattern.test(text)) return "";
  const hiddenSubject = (subject ?? "").trim();
  if (hiddenSubject && text === hiddenSubject) return "";
  return text;
}

/**
 * نص خانة العضوية («مفتاح التعريف»): كل حسابات الزبون المرتبطة مفصولة بفاصلة،
 * ثم الحساب الممسوح الذي ينتظر الحفظ إن لم يكن بينها.
 */
export function membershipFieldText(accounts: readonly (string | null | undefined)[], scanned?: string | null, fallback?: string | null): string {
  const shown: string[] = [];
  const add = (value: string | null | undefined) => {
    const text = savedMembershipIdentity(value);
    if (text && !shown.some((item) => item.toLowerCase() === text.toLowerCase())) shown.push(text);
  };
  accounts.forEach(add);
  if (shown.length === 0) add(fallback);
  add(scanned);
  return shown.join(", ");
}
