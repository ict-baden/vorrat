// SPDX-License-Identifier: MIT
// Eine automatische Regel als Satz: „Definitionsupdates → sofort für alle Gruppen“. Dazu die Prüfung vor dem Speichern.

/** Leere Regel: gibt nichts vor außer dem sicheren Weg über Wellen. */
export const emptyRule = () => ({ products: [], classifications: [], severities: [], action: 'rollout', allGroups: true, groupIds: [], deadlineDays: null, rollout: null });

/**
 * Bedingungen als Listen von Namen. Was es nicht mehr gibt, zählt mit und heißt null.
 * @param {object} def Bedingungen der Regel
 * @param {Map<string, string>} names Kennung → Name für Produkte und Arten
 * @returns {{kinds: Array<string|null>, products: Array<string|null>, severities: string[]}}
 */
export const conditions = (def, names) => ({
  kinds: def.classifications.map(id => names.get(id.toLowerCase()) ?? null), products: def.products.map(id => names.get(id.toLowerCase()) ?? null), severities: def.severities,
});

/** Der Server verlangt ein Produkt oder eine Art; sonst träfe die Regel alles. */
export const isTooWide = (def) => !def.products.length && !def.classifications.length;

/** Definition aus den Werten des Formulars, so wie die API sie nimmt. */
export function definitionOf(v) {
  const direct = v.action !== 'rollout';
  return {
    products: v.products || [], classifications: v.classifications || [], severities: v.severities || [],
    action: direct ? 'approve' : 'rollout', allGroups: direct && v.action === 'all', groupIds: direct && v.action === 'groups' ? v.groupIds || [] : [],
    deadlineDays: direct ? v.deadlineDays ?? null : null, rollout: direct ? null : v.plan,
  };
}

/** Werte des Formulars aus einer Regel. */
export const valuesOf = (rule) => ({
  name: rule.name, enabled: rule.enabled, products: rule.definition.products, classifications: rule.definition.classifications, severities: rule.definition.severities,
  action: rule.definition.action === 'rollout' ? 'rollout' : rule.definition.allGroups ? 'all' : 'groups', groupIds: rule.definition.groupIds, deadlineDays: rule.definition.deadlineDays, plan: rule.definition.rollout,
});
