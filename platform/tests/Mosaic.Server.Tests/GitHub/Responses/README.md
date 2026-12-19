# GitHub responses

Responses captured from GitHub on December 2, 2026 for the [GitHub Integration](https://github.com/mosaic-device/mosaic/wiki/GitHub-Integration) design, for the server's GitHub tests. Each file holds the request `url`, the `status`, the `headers` that matter and the `body`.

Tokens, codes, names, emails, profile pictures, IDs, commit hashes and signatures are replaced, consistently across files. `octo-owner` is the Mosaic owner and `octo-author` opened the pull requests.

| File                                            | What it shows                                                                                        |
| ----------------------------------------------- | ---------------------------------------------------------------------------------------------------- |
| `device-code`, `token-pending`, `token-granted` | Device flow: the code, waiting for the owner, and the granted token                                  |
| `revoke-token`                                  | Revoking the token without the client secret                                                         |
| `notifications-token-rejected`                  | `401` for a request with the revoked token                                                           |
| `notifications-empty`                           | Nothing new                                                                                          |
| `notifications-unchanged`                       | `304` to a request with `If-None-Match`                                                              |
| `notifications-failed-run`                      | A failed workflow run. The subject has no URL; the workflow, result and branch are only in its title |
| `workflow-runs`                                 | The owner's recent runs in that repository                                                           |
| `review-requests-1`                             | Two review requests                                                                                  |
| `review-requests-2`                             | Both threads have a new `updated_at`, with no new activity on either pull request                    |
| `review-requests-3`                             | A third review request, on pull request 1                                                            |
| `review-requests-4`                             | Pull request 1's `reason` is now `mention`, with the same `updated_at`                               |
| `review-requests-5`                             | The same thread, with a new `updated_at` and the comment as its latest                               |
| `pull-1`, `pull-1-timeline`                     | Pull request 1, with a review request and then a mention                                             |
| `pull-3`, `pull-3-timeline`                     | Pull request 3, with only a review request                                                           |

The `review-requests` files keep only the pull request notifications from each response. The rest are unfiltered.

## Approval responses for #191

The approval fixtures retain only fields used by the server. Account IDs, logins, review IDs and repository paths use the same sample names as the other fixtures.

- The requested PR and empty review history are sanitized GitHub GET responses from the notification spike repository.
- The closed PR, merged PR, and approval in review history are sanitized read-only GET responses from Mosaic. The fixtures map these independent snapshots onto the same test PR.
- `approve-withdrawn` is a spike PR captured on December 10, 2026, after its author withdrew the owner's review request.
- `approve-post` is the review GitHub recorded on December 11, 2026, when a paired device approved a spike PR through Mosaic. It was read back from the PR's review list, which returns the same review object as the approval `POST`.
