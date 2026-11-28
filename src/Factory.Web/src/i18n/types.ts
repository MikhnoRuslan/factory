/**
 * The shape another language must follow: every key of the English source, string values.
 * Extra keys are allowed for plural forms that English does not have (Russian `_few`, `_many`).
 */
export type Messages<T> = { [K in keyof T]: T[K] extends string ? string : Messages<T[K]> } & { [extra: string]: unknown }
