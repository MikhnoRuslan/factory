/**
 * The API reports failures as codes with parameters; the UI turns them into text in the current language.
 * The real Factory API returns the same shape as `{ code, params }` in the problem details body.
 */
export type ApiErrorCode =
  | 'repo_url_invalid'
  | 'repo_already_connected'
  | 'repo_unreachable'
  | 'project_name_invalid'
  | 'project_name_reserved'
  | 'project_exists'
  | 'project_unknown'
  | 'project_has_active_tasks'
  | 'project_check_running'
  | 'branch_missing'
  | 'factory_profile_missing'
  | 'profile_invalid'
  | 'profile_outdated'
  | 'answers_required'
  | 'origin_forbidden'
  | 'signed_out'
  | 'access_denied'
  | 'action_pending'
  | 'not_available'
  | 'server_error'
  | 'parallel_range'
  | 'task_unknown'
  | 'title_required'
  | 'branch_name_invalid'
  | 'branch_is_default'
  | 'branch_taken'
  | 'invalid_state'
  | 'comment_required'
  | 'hint_required'
  | 'round_unknown'
  | 'eval_running'
  | 'eval_not_running'
  | 'eval_not_paused'
  | 'eval_case_running'
  | 'eval_unknown'
  | 'eval_case_unknown'
  | 'eval_no_cases'
  | 'eval_suite_unknown'
  | 'eval_tag_unknown'
  | 'eval_dataset_missing'
  | 'readiness_fix_unknown'
  | 'readiness_fix_invalid'
  | 'fact_unknown'
  | 'fact_invalid_state'
  | 'fact_invalid'
  | 'files_outdated'
  | 'files_version_unknown'
  | 'file_unknown'
  | 'file_path_invalid'
  | 'file_content_invalid'
  | 'files_import_empty'
  | 'files_import_nothing'
  | 'files_archive_invalid'
  | 'files_path_missing'
  | 'files_path_link'
  | 'files_import_changed'
  | 'files_source_invalid'
  | 'variables_invalid'
  | 'variables_too_many'
  | 'variable_name_invalid'
  | 'variable_name_reserved'
  | 'variable_duplicate'
  | 'variable_value_invalid'
  | 'variable_value_missing'
  | 'recipients_invalid'
  | 'recipients_too_many'
  | 'recipient_invalid'


export type ErrorParams = Record<string, string | number>

export class FactoryApiError extends Error {
  readonly code: ApiErrorCode
  readonly params: ErrorParams

  constructor(code: ApiErrorCode, params: ErrorParams = {}) {
    super(`${code}${Object.keys(params).length ? ` ${JSON.stringify(params)}` : ''}`)
    this.name = 'FactoryApiError'
    this.code = code
    this.params = params
  }
}
