# Google Antigravity AI Sessions

RedCompute runs Google's official Antigravity CLI over its Agent Client Protocol (ACP) interface. Install the Antigravity provider extension in Leaf and the official `agy` CLI on the computer running RedCompute. The provider finds the per-user Windows install, `~/.local/bin/agy` on Linux, or an executable on PATH. Use the provider's CLI path setting to point to a different official installation. ACP v1, the profile-directory flags and session resume are required. The current protocol fixture was checked against Antigravity CLI 1.5.20. [Google Antigravity CLI setup](https://antigravity.google/docs/getting-started?tab=cli)

## Choose a credential profile

- **Antigravity (Google sign-in)** uses the official personal Google sign-in and your included Gemini quota. Enter the Leaf user ID of the person who will use this profile. The authenticated owner drives each turn directly. Leaf verifies that the request came from a person's signed-in session. Google handles account sign-in. [Google guidance on interactive ACP clients](https://github.com/google-antigravity/antigravity-cli/issues/1493)
- **Antigravity (Gemini API key)** uses a Google AI Studio key entered into the provider's vaulted API key field. Its key is bound to `https://generativelanguage.googleapis.com`. This profile can also be used for delegated and unattended persistent sessions and bills to your Gemini API project. [Google ACP authentication](https://antigravity.google/docs/ide/extensions/acp/#authentication)

A dedicated profile can also be configured with `settings.auth_mode` set to `agent-platform` for Google Cloud Application Default Credentials. Set the project and location in the RedCompute service's environment. Keep separate Leaf provider slugs for separate credentials and persistent sessions.

## What works in the provider

A session exposes the models and thinking levels reported by the running Antigravity harness. The extension includes Carbon and Neon model records for selection. Actual access depends on the Google credential and project. Interactive sessions stream text and thinking, show tool calls and Leaf's approval cards, and can be interrupted. Reopening a recoverable session uses its original Antigravity conversation ID. API and Cloud profiles can pass native appended developer instructions when the installed harness advertises that support.

This version accepts text inputs and uses Leaf's Ask access level. Standalone generate and execute jobs, attachments, external MCP declarations, same-turn steering, rollback, and changing a running session to another harness are outside this version's supported operations. Use a coding session for agentic work.

## Credentialed acceptance

The protocol and package tests run without Google credentials. A Leaf acceptance run uses the exact same installed profile for a create, an ordinary turn, a permission decision, an interrupt, and a resumed turn after RedCompute restarts. Check the provider, requested model, thinking level, transcript, and immutable job ID in Session Info. Run the delegated-session check under the API profile and check that the personal profile refuses agent input. A synthetic key confirms protocol negotiation and model metadata only. A successful Gemini response and entitlement require a real credential.
