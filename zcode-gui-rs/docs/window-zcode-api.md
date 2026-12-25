# window.zcode API surface

Extracted from the Electron preload bundle (`out/preload/index.cjs`).

- Total methods: **145**
- Fully resolved channels: **145**
- Unresolved: none

## browserView (33)

| method | kind | channel(s) | args |
|---|---|---|---|
| `captureBrowserGuestPage` | invoke | zcode:capture-browser-guest-page | t |
| `onFocusTab` | listener | zcode:focus-tab | r, a |
| `onNewTab` | listener | zcode:new-tab | — |
| `onOpenBrowserUrl` | listener | zcode:open-browser-url | r, a |
| `onEmbeddedBrowserPermissionPrompt` | listener | zcode:embedded-browser-permission-prompt | r, a |
| `resolveEmbeddedBrowserPermissionPrompt` | send | zcode:embedded-browser-permission-resolve | t |
| `getEmbeddedBrowserSitePermissions` | invoke | zcode:get-embedded-browser-site-permissions | — |
| `setEmbeddedBrowserSitePermission` | invoke | zcode:set-embedded-browser-site-permission | t |
| `clearEmbeddedBrowserSitePermissions` | invoke | zcode:clear-embedded-browser-site-permissions | — |
| `resetEmbeddedBrowserSitePermission` | invoke | zcode:reset-embedded-browser-site-permission | t |
| `onBrowserViewDownloadStarted` | listener | zcode:browser-view-download-started | r, a |
| `onBrowserViewReady` | listener | zcode:browser-view-ready | r, a |
| `onBrowserViewOperation` | listener | zcode:browser-view-operation | r, a |
| `onBrowserViewViewportChanged` | listener | zcode:browser-view-viewport-changed | r, a |
| `onBrowserViewScreenshotSurfacePrepare` | listener | zcode:browser-view-screenshot-surface-prepare | r, a |
| `onBrowserViewScreenshotSurfaceRelease` | listener | zcode:browser-view-screenshot-surface-release | r, a |
| `browserViewScreenshotSurfaceReady` | send | zcode:browser-view-screenshot-surface-ready | t |
| `onBrowserViewVisibility` | listener | zcode:browser-view-visibility | r, a |
| `onBrowserViewCloseTab` | listener | zcode:browser-view-close-tab | r, a |
| `onBrowserViewSuspend` | listener | zcode:browser-view-suspend | r, a |
| `onBrowserViewRestore` | listener | zcode:browser-view-restore | r, a |
| `browserViewLoadUrl` | invoke | zcode:browser-view-load-url | t |
| `browserViewAttachGuest` | invoke | zcode:browser-view-attach-guest | t |
| `browserViewDetachGuest` | invoke | zcode:browser-view-detach-guest | t |
| `browserViewCloseTab` | invoke | zcode:browser-view-close-tab-from-renderer | t |
| `browserViewReportResidency` | invoke | zcode:browser-view-report-residency | t |
| `browserViewPromoteDraftTabs` | invoke | zcode:browser-view-promote-draft-tabs | t |
| `browserViewSuspendReady` | invoke | zcode:browser-view-suspend-ready | t |
| `browserViewEnsureResident` | invoke | zcode:browser-view-ensure-resident | t |
| `browserViewRestoreTabs` | invoke | zcode:browser-view-restore-tabs | t |
| `browserViewUpdateViewport` | invoke | zcode:browser-view-update-viewport | t |
| `importChromeBrowserData` | invoke | zcode:import-chrome-browser-data | t |
| `clearEmbeddedBrowserData` | invoke | zcode:clear-embedded-browser-data | t |

## window-controls (32)

| method | kind | channel(s) | args |
|---|---|---|---|
| `syncWindowTabs` | send | zcode:sync-window-tabs | t |
| `syncWindowUnreadCount` | send | zcode:sync-window-unread-count | t |
| `syncAppSettings` | send | zcode:sync-app-settings | t |
| `getCloseToTrayCapability` | invoke | zcode:get-close-to-tray-capability | — |
| `setShortcutRecordingActive` | send | zcode:set-shortcut-recording-active | t |
| `onCloseActiveContextRequest` | listener | zcode:close-active-context-request | — |
| `onOpenWorkspace` | listener | zcode:open-workspace | — |
| `onOpenWorkspacePath` | listener | zcode:open-workspace-path | — |
| `onOpenFeedbackDialog` | listener | zcode:open-feedback-dialog | — |
| `onOpenTicketsPanel` | listener | zcode:open-tickets-panel | — |
| `onWindowFullscreenChanged` | listener | zcode:window-fullscreen-changed | r, a |
| `getDesktopWindowChromeState` | invoke | zcode:get-desktop-window-chrome-state | — |
| `onDesktopWindowChromeStateChanged` | listener | zcode:desktop-window-chrome-state-changed | r, a |
| `getWindowControlsOverlayMetrics` | sync | local (no IPC) | — |
| `onWindowControlsOverlayChanged` | listener | zcode:window-controls-overlay-changed | r, a |
| `getDesktopZoomLevel` | invoke | zcode:get-desktop-zoom-level | — |
| `onDesktopZoomLevelChanged` | listener | zcode:desktop-zoom-level-changed | r, a |
| `onAppControlNavigationMessage` | listener | zcode:app-control-navigation | r, a |
| `sendAppControlNavigation` | send | zcode:app-control-navigation | t |
| `openCuaPermissionOnboarding` | invoke | zcode:open-cua-permission-onboarding | t |
| `cancelCuaPermissionOnboarding` | send | zcode:cancel-cua-permission-onboarding | t |
| `prepareCuaHelperPermissionDrag` | invoke | zcode:prepare-cua-helper-permission-drag | — |
| `startCuaHelperPermissionDrag` | send | zcode:start-cua-helper-permission-drag | — |
| `captureWindowScreenshot` | invoke | zcode:capture-window-screenshot | — |
| `onSettingsChanged` | listener | zcode:settings-changed | — |
| `onApplicationLocaleChanged` | listener | zcode:application-locale-changed | r, a |
| `openUpdateStatusWindow` | invoke | zcode:open-update-status-window | — |
| `executeDesktopCommand` | invoke | zcode:execute-desktop-command | t |
| `setApplicationLocale` | invoke | zcode:set-application-locale | t |
| `getSystemLocale` | invoke | zcode:get-system-locale | — |
| `setTitleBarTheme` | invoke | zcode:set-title-bar-theme | t |
| `getDeviceId` | invoke | zcode:get-device-id | — |

## file-dialog (17)

| method | kind | channel(s) | args |
|---|---|---|---|
| `selectDirectory` | invoke | zcode:select-directory | — |
| `selectDirectories` | invoke | zcode:select-directories | — |
| `selectFile` | invoke | zcode:select-file | — |
| `selectFiles` | invoke | zcode:select-files | — |
| `saveFile` | invoke | zcode:save-file | t |
| `printPageToPdf` | invoke | zcode:print-to-pdf | — |
| `getPathForFile` | sync | local (no IPC) | t |
| `createTempTextAttachment` | invoke | zcode:create-temp-text-attachment | t |
| `materializeWorkflowArtifactFile` | invoke | zcode:materialize-workflow-artifact-file | t |
| `openExternal` | send | zcode:open-external | t |
| `openInFileManager` | invoke | zcode:open-in-file-manager | t |
| `openExternalFile` | invoke | zcode:open-external-file | t |
| `getInstalledEditors` | invoke | zcode:get-installed-editors | t |
| `getFileApplications` | invoke | zcode:get-file-applications | t |
| `openFileWithApplication` | invoke | zcode:open-file-with-application | t, n |
| `getApplicationIcon` | invoke | zcode:get-application-icon | t |
| `openInEditor` | invoke | zcode:open-in-editor | t, n, r |

## telemetry (15)

| method | kind | channel(s) | args |
|---|---|---|---|
| `log` | send | zcode:log | t, n |
| `onRemoteConnectionLog` | listener | zcode:remote-connection-log | r, a |
| `onExtensionNotificationClick` | listener | zcode:extension-notification-click | r, a |
| `onTaskNotificationClick` | listener | zcode:task-notification-click | r, a |
| `syncTelemetryContext` | send | zcode:sync-telemetry-context | t |
| `reportTelemetryEvent` | invoke | zcode:report-telemetry-event | t |
| `reportArmsCustomEvent` | invoke | zcode:report-arms-custom-event | t |
| `getRendererActionTraceConfig` | invoke | zcode:get-renderer-action-trace-config | — |
| `onRendererActionTraceConfigChanged` | listener | zcode:renderer-action-trace-config-changed | r, a |
| `reportLocalTtftBatch` | send | zcode:report-local-ttft-batch | t |
| `reportRendererActionTraceBatch` | send | zcode:report-renderer-action-trace-batch | t |
| `reportRendererHeapSample` | send | zcode:report-renderer-heap-sample | t |
| `showTaskNotification` | send | zcode:show-task-notification | t |
| `showExtensionNotification` | invoke | zcode:show-extension-notification | t |
| `exportLogs` | invoke | zcode:export-logs | — |

## update (12)

| method | kind | channel(s) | args |
|---|---|---|---|
| `onUpdateCheckResult` | listener | zcode:update-check-result | r, a |
| `getUpdateState` | invoke | zcode:get-update-state | — |
| `downloadUpdate` | invoke | zcode:download-update | — |
| `cancelUpdateDownload` | invoke | zcode:cancel-update-download | — |
| `getAutoUpdatePreferences` | invoke | zcode:get-auto-update-preferences | — |
| `setAutoDownloadAndInstallUpdates` | invoke | zcode:set-auto-download-and-install-updates | t |
| `onUpdateStateChanged` | listener | zcode:update-state-changed | — |
| `onUpdateReady` | listener | zcode:update-ready | — |
| `onPostUpdateReleaseNotes` | listener | zcode:post-update-release-notes | — |
| `acknowledgePostUpdateReleaseNotes` | invoke | zcode:ack-post-update-release-notes | t |
| `skipUpdateVersion` | invoke | zcode:skip-update-version | t |
| `quitAndInstallUpdate` | invoke | zcode:quit-and-install-update | — |

## webRemoteControl (8)

| method | kind | channel(s) | args |
|---|---|---|---|
| `startWebRemoteControl` | invoke | zcode:start-web-remote-control | t |
| `stopWebRemoteControl` | invoke | zcode:stop-web-remote-control | — |
| `getWebRemoteControlStatus` | invoke | zcode:get-web-remote-control-status | — |
| `onWebRemoteControlStatusChanged` | listener | zcode:web-remote-control-status-changed | r, a |
| `syncWebRemoteControlWorkspaces` | send | zcode:sync-web-remote-control-workspaces | t |
| `onWebRemoteControlReconnectWorkspace` | listener | zcode:web-remote-control-reconnect-workspace | r, a |
| `onWebRemoteControlRendererAction` | listener | zcode:web-remote-control-renderer-action | r, a |
| `notifyWebRemoteControlAuthStateChanged` | send | zcode:web-remote-control-auth-state-changed | t |

## remote (7)

| method | kind | channel(s) | args |
|---|---|---|---|
| `connectRemote` | invoke | zcode:connect-remote | t, n, r |
| `requestSourceSettingsAttachment` | invoke | zcode:request-source-settings-attachment | t |
| `cancelPendingRemoteConnection` | invoke | zcode:cancel-pending-remote-connection | t |
| `bindRemoteWorkspaceSessionContext` | invoke | zcode:bind-remote-workspace-session-context | t |
| `disposeRemoteSession` | invoke | zcode:dispose-remote-session | t |
| `onRemoteSessionClosed` | listener | zcode:remote-session-closed | r, a |
| `onRemoteSessionReconnected` | listener | zcode:remote-session-reconnected | r, a |

## workspace (6)

| method | kind | channel(s) | args |
|---|---|---|---|
| `activateOrSetWorkspace` | invoke | zcode:activate-or-set-workspace | t |
| `canOpenCommunity` | invoke | zcode:can-open-community | t |
| `registerOAuthState` | send | zcode:oauth-register-state | t |
| `onOAuthCallback` | listener | zcode:oauth-callback-handled, zcode:oauth-callback | — |
| `onPaymentCallback` | listener | zcode:payment-callback | r, a |
| `onShareImport` | listener | zcode:share-import | — |

## docker (4)

| method | kind | channel(s) | args |
|---|---|---|---|
| `isDockerAvailable` | invoke | zcode:is-docker-available | — |
| `listWSLDistros` | invoke | zcode:list-wsl-distros | — |
| `listDockerContainers` | invoke | zcode:list-docker-containers | — |
| `listSSHConfigAliases` | invoke | zcode:list-ssh-config-aliases | — |

## mcp (3)

| method | kind | channel(s) | args |
|---|---|---|---|
| `loadMcpFromUserDirectory` | invoke | zcode:load-mcp-from-user-directory | t |
| `saveMcpToUserDirectory` | invoke | zcode:save-mcp-to-user-directory | t |
| `migrateLegacyCommonMcp` | invoke | zcode:migrate-legacy-common-mcp | t |

## microphone (3)

| method | kind | channel(s) | args |
|---|---|---|---|
| `ensureMicrophoneAccess` | invoke | zcode:microphone-access | — |
| `resetMicrophoneAccess` | invoke | zcode:reset-microphone-access | — |
| `openMicrophoneSettings` | invoke | zcode:open-microphone-settings | t |

## session (3)

| method | kind | channel(s) | args |
|---|---|---|---|
| `syncActiveTaskSession` | send | zcode:sync-active-task-session | t |
| `onNewTask` | listener | zcode:new-task | — |
| `getDesktopSessionActivity` | invoke | zcode:get-desktop-session-activity | — |

## app-settings (2)

| method | kind | channel(s) | args |
|---|---|---|---|
| `notifyRendererReady` | send | zcode:renderer-ready | — |
| `getZCodeStdioTapDevState` | invoke | zcode:get-zcode-stdio-tap-dev-state | — |

## Listener channels (.on() registrations across preload)

- `zcode:application-locale-changed`
- `zcode:browser-view-close-tab`
- `zcode:browser-view-download-started`
- `zcode:browser-view-operation`
- `zcode:browser-view-ready`
- `zcode:browser-view-restore`
- `zcode:browser-view-screenshot-surface-prepare`
- `zcode:browser-view-screenshot-surface-release`
- `zcode:browser-view-suspend`
- `zcode:browser-view-viewport-changed`
- `zcode:browser-view-visibility`
- `zcode:close-active-context-request`
- `zcode:database-startup-state`
- `zcode:desktop-window-chrome-state-changed`
- `zcode:desktop-zoom-level-changed`
- `zcode:embedded-browser-permission-prompt`
- `zcode:extension-notification-click`
- `zcode:focus-tab`
- `zcode:new-tab`
- `zcode:new-task`
- `zcode:oauth-callback`
- `zcode:open-browser-url`
- `zcode:open-feedback-dialog`
- `zcode:open-tickets-panel`
- `zcode:open-workspace`
- `zcode:open-workspace-path`
- `zcode:payment-callback`
- `zcode:plugin-sandbox-ports`
- `zcode:post-update-release-notes`
- `zcode:remote-connection-log`
- `zcode:remote-session-closed`
- `zcode:remote-session-reconnected`
- `zcode:renderer-action-trace-config-changed`
- `zcode:scoped-service-port`
- `zcode:scoped-service-port-released`
- `zcode:service-port`
- `zcode:settings-changed`
- `zcode:share-import`
- `zcode:source-settings-service-port`
- `zcode:task-notification-click`
- `zcode:task-notification-sound`
- `zcode:update-check-result`
- `zcode:update-ready`
- `zcode:update-state-changed`
- `zcode:web-remote-control-reconnect-workspace`
- `zcode:web-remote-control-renderer-action`
- `zcode:web-remote-control-status-changed`
- `zcode:window-controls-overlay-changed`
- `zcode:window-fullscreen-changed`

