/** Compact decimal token counts; exact values remain available in accessible labels. */
export function formatTokens(value: number): string {
  const units = [[1e12, "T"], [1e9, "B"], [1e6, "M"], [1e3, "K"]] as const;
  for (const [scale, suffix] of units) {
    if (Math.abs(value) >= scale) return `${Number((value / scale).toFixed(2))}${suffix}`;
  }
  return String(value);
}
