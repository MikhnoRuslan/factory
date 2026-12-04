// Strings of the newTask area.
export const newTask = {
  title: 'New task',
  subtitle: 'Describe the task in plain text. The agent will ask clarifying questions, then show a plan for approval.',
  project: 'Project',
  taskTitle: 'Title',
  titlePlaceholder: 'e.g. Export orders to CSV',
  description: 'What needs to be done',
  descriptionPlaceholder: 'What the result should be, constraints, links to similar code. Short is fine — the agent will ask.',
  titleError: 'Title: at least 5 characters',
  descriptionError: 'Describe the task in more detail: at least 20 characters',
  hint: 'Next: Refinement (questions) → Planning (two plans and a synthesis) → your approval → implementation.',
  create: 'Create task',
  cancel: 'Cancel',
  created: 'Task {{id}} created, the agent is studying it',
  branch: 'Branch (optional)',
  branchHint: 'A new branch from the default one. Empty: factory/<task>. If the name is taken on the remote, the task gets it with a suffix (-2).',
}
