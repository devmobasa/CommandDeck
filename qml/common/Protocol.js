.pragma library
// Generated from Core and ExtensionProtocol. Run scripts/generate-protocol-contract.sh; do not edit.
var Version = 3;

var EnvironmentVariableNames = Object.freeze({
  AndroidHome: "ANDROID_HOME",
  AndroidSdkRoot: "ANDROID_SDK_ROOT",
  CargoHome: "CARGO_HOME",
  ClaudeConfigDirectory: "CLAUDE_CONFIG_DIR",
  CodexHome: "CODEX_HOME",
  CondaPackageDirectories: "CONDA_PKGS_DIRS",
  CudaCachePath: "CUDA_CACHE_PATH",
  DbusSessionBusAddress: "DBUS_SESSION_BUS_ADDRESS",
  DotnetRoot: "DOTNET_ROOT",
  EnableDiagnostics: "DOTNET_EnableDiagnostics",
  ExecutablePath: "PATH",
  GcHeapHardLimit: "DOTNET_GCHeapHardLimit",
  GcRegionRange: "DOTNET_GCRegionRange",
  GcRegionSize: "DOTNET_GCRegionSize",
  GcServer: "DOTNET_gcServer",
  GoModuleCache: "GOMODCACHE",
  GoPath: "GOPATH",
  GradleUserHome: "GRADLE_USER_HOME",
  Home: "HOME",
  HyprlandInstanceSignature: "HYPRLAND_INSTANCE_SIGNATURE",
  Language: "LANG",
  LocaleAll: "LC_ALL",
  MallocArenaMaximum: "MALLOC_ARENA_MAX",
  MiseDataDirectory: "MISE_DATA_DIR",
  NoColor: "NO_COLOR",
  NpmCache: "npm_config_cache",
  NuGetHttpCachePath: "NUGET_HTTP_CACHE_PATH",
  NuGetPackages: "NUGET_PACKAGES",
  NuGetPluginsCachePath: "NUGET_PLUGINS_CACHE_PATH",
  NvmDirectory: "NVM_DIR",
  OmarchyPath: "OMARCHY_PATH",
  PnpmHome: "PNPM_HOME",
  PyenvRoot: "PYENV_ROOT",
  RustupHome: "RUSTUP_HOME",
  TemporaryDirectory: "TMPDIR",
  Terminal: "TERM",
  TieredPgo: "DOTNET_TieredPGO",
  UvPythonInstallDirectory: "UV_PYTHON_INSTALL_DIR",
  VoltaHome: "VOLTA_HOME",
  WaylandDisplay: "WAYLAND_DISPLAY"
});

var XdgEnvironmentNames = Object.freeze({
  CacheHome: "XDG_CACHE_HOME",
  ConfigDirectories: "XDG_CONFIG_DIRS",
  ConfigHome: "XDG_CONFIG_HOME",
  CurrentDesktop: "XDG_CURRENT_DESKTOP",
  DataDirectories: "XDG_DATA_DIRS",
  DataHome: "XDG_DATA_HOME",
  RuntimeDirectory: "XDG_RUNTIME_DIR",
  StateHome: "XDG_STATE_HOME"
});

var Operations = Object.freeze({
  AgentBackendsGet: "agent.backends.get",
  AgentClear: "agent.clear",
  AgentContextResolve: "agent.context.resolve",
  AgentConversationGet: "agent.conversation.get",
  AgentGrantsAdd: "agent.grants.add",
  AgentGrantsClear: "agent.grants.clear",
  AgentGrantsGet: "agent.grants.get",
  AgentGrantsRemove: "agent.grants.remove",
  AgentLoginCancel: "agent.login.cancel",
  AgentLoginComplete: "agent.login.complete",
  AgentLoginStart: "agent.login.start",
  AgentLogout: "agent.logout",
  AgentModelsGet: "agent.models.get",
  AgentOperationsGet: "agent.operations.get",
  AgentOutput: "agent.output",
  AgentPreferencesGet: "agent.preferences.get",
  AgentPreferencesUpdate: "agent.preferences.update",
  AgentPrewarm: "agent.prewarm",
  AgentStatusGet: "agent.status.get",
  AgentTrustChallenge: "agent.trust.challenge",
  AgentTrustGet: "agent.trust.get",
  AgentTrustUpdate: "agent.trust.update",
  AgentTurnCancel: "agent.turn.cancel",
  AgentTurnInput: "agent.turn.input",
  AgentTurnStart: "agent.turn.start",
  AiClear: "ai.clear",
  AiModelsGet: "ai.models.get",
  AiOutput: "ai.output",
  AiPreflight: "ai.preflight",
  AiProvidersDelete: "ai.providers.delete",
  AiProvidersGet: "ai.providers.get",
  AiProvidersSave: "ai.providers.save",
  AiProvidersTest: "ai.providers.test",
  AiSelectionGet: "ai.selection.get",
  AiSelectionUpdate: "ai.selection.update",
  AiSettingsGet: "ai.settings.get",
  AiSettingsUpdate: "ai.settings.update",
  AiStart: "ai.start",
  AiTemplatesDelete: "ai.templates.delete",
  AiTemplatesGet: "ai.templates.get",
  AiTemplatesSave: "ai.templates.save",
  AliasSet: "alias.set",
  Bootstrap: "bootstrap",
  Cancel: "cancel",
  CatalogInspect: "catalog.inspect",
  ClipboardAction: "clipboard.action",
  ClipboardActionsPrepare: "clipboard.actions.prepare",
  ClipboardClose: "clipboard.close",
  ClipboardMigrationAcknowledge: "clipboard.migration.acknowledge",
  ClipboardOpen: "clipboard.open",
  ClipboardPreview: "clipboard.preview",
  ClipboardQuery: "clipboard.query",
  ClipboardReleaseAbort: "clipboard.release.abort",
  ClipboardSettingsGet: "clipboard.settings.get",
  ClipboardSettingsSet: "clipboard.settings.set",
  CustomizationsExport: "customizations.export",
  CustomizationsReset: "customizations.reset",
  DatabaseIntegrity: "database.integrity",
  DatabaseOptimize: "database.optimize",
  DatabasePurge: "database.purge",
  DatabaseRepair: "database.repair",
  ExtensionAction: "extension.action",
  ExtensionClose: "extension.close",
  ExtensionOpen: "extension.open",
  ExtensionPresent: "extension.present",
  ExtensionsManage: "extensions.manage",
  FavoriteMove: "favorite.move",
  FavoriteRemoveOrphan: "favorite.remove-orphan",
  FavoriteReorder: "favorite.reorder",
  FavoriteSet: "favorite.set",
  FilesBatch: "files.batch",
  FilesClear: "files.clear",
  FilesSelect: "files.select",
  FilterAliasSet: "filter-alias.set",
  HiddenList: "hidden.list",
  HiddenRestore: "hidden.restore",
  HiddenSet: "hidden.set",
  IndexAdd: "index.add",
  IndexDisable: "index.disable",
  IndexEnable: "index.enable",
  IndexExclusionAdd: "index.exclusion.add",
  IndexExclusionDisable: "index.exclusion.disable",
  IndexExclusionEnable: "index.exclusion.enable",
  IndexExclusionRemove: "index.exclusion.remove",
  IndexExclusionUpdate: "index.exclusion.update",
  IndexPause: "index.pause",
  IndexRemove: "index.remove",
  IndexResume: "index.resume",
  IndexReveal: "index.reveal",
  IndexRoots: "index.roots",
  IndexRootsImport: "index.roots.import",
  Invoke: "invoke",
  LauncherOpenCancel: "launcher.open.cancel",
  PackageCancel: "package.cancel",
  PackageCommit: "package.commit",
  PackagePreview: "package.preview",
  PackageSearch: "package.search",
  Ping: "ping",
  PreferencesGet: "preferences.get",
  PreferencesUpdate: "preferences.update",
  Preview: "preview",
  PrivacyAudit: "privacy.audit",
  QueryHistoryDelete: "history.delete",
  QueryHistoryGet: "history.get",
  QueryHistoryReset: "history.reset",
  QuicklinksDisable: "quicklinks.disable",
  QuicklinksEnable: "quicklinks.enable",
  QuicklinksGet: "quicklinks.get",
  QuicklinksRemove: "quicklinks.remove",
  QuicklinksSave: "quicklinks.save",
  Reindex: "reindex",
  SavedSearchDelete: "saved-search.delete",
  SavedSearchGet: "saved-search.get",
  SavedSearchSave: "saved-search.save",
  Search: "search",
  ShortcutExport: "shortcut.export",
  ShortcutHotkey: "shortcut.hotkey",
  ShortcutRecordStart: "shortcut.record.start",
  ShortcutRecordStop: "shortcut.record.stop",
  ShortcutResetAll: "shortcut.reset-all",
  ShortcutRestore: "shortcut.restore",
  ShortcutSet: "shortcut.set",
  Status: "status",
  Suggest: "suggest"
});

var Messages = Object.freeze({
  ActionResult: "action-result",
  AgentBackendsResult: "agent-backends-result",
  AgentConversationResult: "agent-conversation-result",
  AgentEvent: "agent-event",
  AgentGrantsResult: "agent-grants-result",
  AgentLoginResult: "agent-login-result",
  AgentModelsResult: "agent-models-result",
  AgentOperationsResult: "agent-operations-result",
  AgentPreferencesResult: "agent-preferences-result",
  AgentStatusResult: "agent-status-result",
  AgentTrustChallengeResult: "agent-trust-challenge-result",
  AgentTrustResult: "agent-trust-result",
  AiChunk: "ai-chunk",
  AiDone: "ai-done",
  AiModelsResult: "ai-models-result",
  AiPreflightResult: "ai-preflight-result",
  AiProviderSaveResult: "ai-provider-save-result",
  AiProviderTestResult: "ai-provider-test-result",
  AiProvidersResult: "ai-providers-result",
  AiSelectionResult: "ai-selection-result",
  AiSettingsResult: "ai-settings-result",
  AiStatus: "ai-status",
  AiTemplatesResult: "ai-templates-result",
  BootstrapResult: "bootstrap-result",
  CatalogInspection: "catalog-inspection",
  CatalogMaintenanceResult: "catalog-maintenance-result",
  ClipboardResult: "clipboard-result",
  CustomizationResult: "customization-result",
  Done: "done",
  Error: "error",
  ExportResult: "export-result",
  ExtensionSession: "extension-session",
  ExtensionsResult: "extensions-result",
  FileSelection: "file-selection",
  FilterAliasResult: "filter-alias-result",
  HiddenItemsResult: "hidden-items-result",
  IndexRootsResult: "index.roots.result",
  PackageCommitResult: "package-commit-result",
  PackagePreviewResult: "package-preview-result",
  PackageSearchResult: "package-search-result",
  Pong: "pong",
  PreferencesResult: "preferences-result",
  PreviewResult: "preview-result",
  PrivacyAuditResult: "privacy-audit-result",
  Progress: "progress",
  QueryHistoryResult: "query-history-result",
  QuicklinksResult: "quicklinks-result",
  Result: "result",
  SavedSearchResult: "saved-search-result",
  Status: "status",
  SuggestionsResult: "suggestions-result"
});

var ResultKinds = Object.freeze({
  AiCommand: "ai-command",
  Application: "application",
  Assistant: "assistant",
  Calculator: "calculator",
  Configuration: "configuration",
  CustomCommand: "custom-command",
  Emoji: "emoji",
  ExtensionCommand: "extension-command",
  File: "file",
  Mail: "mail",
  Omarchy: "omarchy",
  Process: "process",
  Quicklink: "quicklink",
  SavedSearch: "saved-search",
  Setting: "setting",
  Status: "status",
  Tab: "tab",
  Theme: "theme",
  Timezone: "timezone",
  WebSearch: "web-search",
  Window: "window",
  Workspace: "workspace"
});

var SearchFilterIds = Object.freeze({
  Ai: "ai",
  Applications: "applications",
  Clipboard: "clipboard",
  Commands: "commands",
  Configuration: "configuration",
  DesktopControls: "desktop-controls",
  Emoji: "emoji",
  Files: "files",
  Folders: "folders",
  Herdr: "herdr",
  HerdrFamilyPrefix: "herdr",
  HerdrSpaces: "herdr-spaces",
  HerdrTabs: "herdr-tabs",
  Hey: "hey",
  OmarchyControl: "omarchy-control",
  Projects: "projects",
  Quicklinks: "quicklinks",
  Scripts: "scripts",
  Services: "services",
  Snippets: "snippets",
  SystemMenu: "system-menu",
  Themes: "themes",
  Timezone: "timezone",
  WebSearch: "web-search",
  Windows: "windows",
  Workspaces: "workspaces"
});

var SourceIds = Object.freeze({
  Ai: "ai",
  Applications: "applications",
  Calculator: "calculator",
  Clipboard: "clipboard",
  CommandsQuicklinks: "commands-quicklinks",
  Configuration: "configuration",
  DesktopControls: "desktop-controls",
  Emoji: "emoji",
  Files: "files",
  Folders: "folders",
  Herdr: "herdr",
  Hey: "hey",
  OmarchyControl: "omarchy-control",
  OmarchySystem: "omarchy-system",
  Processes: "processes",
  Projects: "projects",
  Scripts: "scripts",
  Settings: "settings",
  Snippets: "snippets",
  Status: "status",
  SystemdUnits: "systemd-units",
  Themes: "themes",
  Timezone: "timezone",
  WebSearch: "web-search",
  WindowsWorkspaces: "windows-workspaces"
});

var ProviderIds = Object.freeze({
  Agent: "agent",
  Ai: "ai",
  Applications: "applications",
  ApplicationsFastPath: "applications-fast-path",
  Assistant: "assistant",
  Calculator: "calculator",
  Catalog: "catalog",
  Clipboard: "clipboard",
  Commands: "commands",
  Config: "config",
  DesktopControls: "desktop-controls",
  Emoji: "emoji",
  Extensions: "extensions",
  Fallback: "fallback",
  Files: "files",
  Folders: "folders",
  Herdr: "herdr",
  Hey: "hey",
  Hyprland: "hyprland",
  Omarchy: "omarchy",
  OmarchyMenu: "omarchy-menu",
  Processes: "processes",
  Projects: "projects",
  Quicklinks: "quicklinks",
  RunCommand: "run-command",
  SavedSearch: "saved-search",
  Scripts: "scripts",
  Settings: "settings",
  Snippets: "snippets",
  SystemdUnits: "systemd-units",
  Themes: "themes",
  Timezone: "timezone",
  WebSearch: "web-search"
});

var ActionKinds = Object.freeze({
  AgentOpen: "agent-open",
  AgentPrompt: "agent-prompt",
  AiPrompt: "ai-prompt",
  ApplyQuery: "apply-query",
  ApplySavedSearch: "apply-saved-search",
  BrowseFolder: "browse-folder",
  BrowseHerdrTabs: "browse-herdr-tabs",
  BrowseOmarchyMenu: "browse-omarchy-menu",
  ClipboardHistory: "clipboard-history",
  CollectFile: "collect-file",
  CopyText: "copy-text",
  EditAtLine: "edit-at-line",
  ExtensionOpen: "extension-open",
  HerdrCreateTab: "herdr-create-tab",
  HerdrFocus: "herdr-focus",
  HerdrOpenProject: "herdr-open-project",
  HerdrRenameTab: "herdr-rename-tab",
  HeyInstall: "hey-install",
  HeyOpen: "hey-open",
  HeyOpenPage: "hey-open-page",
  HeyReadThread: "hey-read-thread",
  HeySignIn: "hey-sign-in",
  HeyTriage: "hey-triage",
  HyprlandDispatch: "hyprland-dispatch",
  LaunchArgv: "launch-argv",
  LaunchDesktop: "launch-desktop",
  OpenClipboardHistory: "open-clipboard-history",
  OpenPath: "open-path",
  OpenSettings: "open-settings",
  OpenUrl: "open-url",
  ProcessSignal: "process-signal",
  ResetRanking: "reset-ranking",
  RevealPath: "reveal-path",
  RunArgv: "run-argv",
  RunScript: "run-script",
  RunTrustedShell: "run-trusted-shell",
  SnippetCopy: "snippet-copy",
  SnippetPreview: "snippet-preview",
  SystemdUnit: "systemd-unit"
});

var SystemdUnitActionIds = Object.freeze({
  CopyUnit: "copy-unit",
  Edit: "edit",
  Logs: "logs",
  Restart: "restart",
  Start: "start",
  Status: "status",
  Stop: "stop"
});

var FileSelectionActionIds = Object.freeze({
  CopyPaths: "copy-paths",
  Open: "open"
});

var AgentLoginActionIds = Object.freeze({
  CopyCode: "copy-code",
  CopyUrl: "copy-url",
  OpenUrl: "open-url"
});

var ExtensionActionKinds = Object.freeze({
  Callback: "callback",
  CopyText: "copy-text",
  OpenUrl: "open-url"
});

var ClipboardPresentationKinds = Object.freeze({
  Files: "files",
  Images: "images",
  Links: "links",
  Text: "text"
});

var ClipboardActionIds = Object.freeze({
  Clear: "clear",
  Copy: "copy",
  Delete: "delete",
  Keywords: "keywords",
  Open: "open",
  Pin: "pin",
  SequenceStart: "sequence-start",
  Unpin: "unpin"
});

var ClipboardHandlerStatuses = Object.freeze({
  ActionsBusy: "ActionsBusy",
  CheckTimedOut: "CheckTimedOut",
  HandlerDiscoveryUnavailable: "HandlerDiscoveryUnavailable",
  InvalidAssociations: "InvalidAssociations",
  NoAssociations: "NoAssociations",
  Resolved: "Resolved"
});

var ClipboardHandlerReasons = Object.freeze({
  ExecutableUnavailable: "ExecutableUnavailable",
  UnsupportedActivation: "UnsupportedActivation",
  UnsupportedTerminalLaunch: "UnsupportedTerminalLaunch"
});

var ClipboardHandlerRanks = Object.freeze({
  Declared: "declared",
  Default: "default",
  Preferred: "preferred"
});

var ExtensionSessionStatuses = Object.freeze({
  Closed: "closed",
  Completed: "completed",
  Confirmation: "confirmation",
  Failed: "failed",
  Ready: "ready",
  Running: "running",
  Starting: "starting",
  View: "view",
  Working: "working"
});

var ExtensionFeatures = Object.freeze({
  Brokers: "brokers@1",
  Commands: "commands@1",
  CopyText: "effects.copy-text@1",
  CopyTextAction: "actions.copy-text@1",
  DetailView: "views.detail@1",
  DevelopmentDebug: "development.debug@1",
  ErrorCodes: "errors.codes@1",
  FormView: "views.form@1",
  ListView: "views.list@1",
  NoViewCommands: "commands.no-view@1",
  OpenUrlAction: "actions.open-url@1",
  Pagination: "views.pagination@1",
  PngAssets: "assets.png@1",
  RemoteSearch: "views.remote-search@1",
  Search: "search@1",
  Settings: "settings@1",
  Storage: "storage@1",
  ViewStack: "views.stack@1"
});

var ExtensionViewKinds = Object.freeze({
  Detail: "detail",
  Form: "form",
  List: "list"
});

var ExtensionFormFieldKinds = Object.freeze({
  Checkbox: "checkbox",
  Choice: "choice",
  Multiline: "multiline",
  Text: "text"
});

var ExtensionManagementActions = Object.freeze({
  Attach: "attach",
  Configure: "configure",
  ConnectionLogin: "connection-login",
  ConnectionRemove: "connection-remove",
  ConnectionSet: "connection-set",
  Connections: "connections",
  Debug: "debug",
  DebugStop: "debug-stop",
  Disable: "disable",
  EffectsReset: "effects-reset",
  Enable: "enable",
  GlobalSearch: "global-search",
  Grants: "grants",
  Inspect: "inspect",
  Install: "install",
  List: "list",
  Logs: "logs",
  Remove: "remove",
  Rollback: "rollback"
});

var ExtensionConnectionKinds = Object.freeze({
  Files: "files",
  Http: "http"
});

var ExtensionCredentialKinds = Object.freeze({
  None: "none",
  OAuth: "oauth",
  SessionBearer: "session-bearer",
  SystemdBearer: "systemd-bearer"
});

var ExtensionPermissionIds = Object.freeze({
  ClipboardWrite: "clipboard.write",
  DesktopOpenUrl: "desktop.open-url",
  FilesRead: "files.read",
  HttpRequest: "http.request",
  SecretsUse: "secrets.use",
  StorageRead: "storage.read",
  StorageWrite: "storage.write"
});

var RuntimeHealthStates = Object.freeze({
  Available: "available",
  Degraded: "degraded",
  Disabled: "disabled",
  Inactive: "inactive",
  Unavailable: "unavailable"
});

var IndexWorkStates = Object.freeze({
  Failed: "failed",
  Pending: "pending",
  Stale: "stale"
});

var IndexExclusionSources = Object.freeze({
  BuiltIn: "builtin",
  User: "user"
});

var IndexExclusionCategories = Object.freeze({
  Agents: "agents",
  Applications: "applications",
  Caches: "caches",
  Containers: "containers",
  Packages: "packages"
});

var QueryFieldIds = Object.freeze({
  Config: "config",
  Content: "content",
  Metadata: "metadata",
  Path: "path",
  Title: "title"
});

var RankingFieldNames = Object.freeze({
  Config: "config",
  Content: "content",
  Metadata: "metadata",
  Path: "path",
  Subtitle: "subtitle",
  Title: "title"
});

var EditorArgumentTokens = Object.freeze({
  Column: "{column}",
  Key: "{key}",
  Line: "{line}",
  Path: "{path}"
});

var EditorAdapter = Object.freeze({
  GenericLineTemplate: "\u002B{line}",
  GraphicalArguments: ["--goto","{path}:{line}:{column}"],
  GraphicalExecutable: "code",
  GraphicalLocationTemplate: "{path}:{line}:{column}",
  TerminalArguments: ["\u002Bcall cursor({line},{column})","{path}"],
  TerminalCursorTemplate: "\u002Bcall cursor({line},{column})",
  TerminalExecutable: "nvim"
});

var UrlSyntax = Object.freeze({
  HttpPrefix: "http://",
  HttpsPrefix: "https://"
});

var UrlTemplateTokens = Object.freeze({
  Query: "{query}"
});

var AiTemplateTokens = Object.freeze({
  InputPlaceholder: "{{input}}"
});

var AliasValidator = Object.freeze({
  InvalidMessage: "Aliases must be 1-32 ASCII letters, digits, dots, underscores, or hyphens.",
  Pattern: "^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$",
  ReservedMessage: "Alias \u0027{0}\u0027 is reserved by launcher syntax."
});

var QuicklinkIdentity = Object.freeze({
  UserQuicklinkPrefix: "user-"
});

var QuicklinkStoreActions = Object.freeze({
  Disable: "disable",
  Enable: "enable",
  Remove: "remove",
  Save: "save"
});

var QuicklinkSources = Object.freeze({
  Configured: "configured",
  User: "user"
});

var ClipboardShortcut = Object.freeze({
  Default: "CTRL\u002BSHIFT\u002BV",
  ReservedCopyChord: "CTRL\u002BSHIFT\u002BC"
});

var ExtensionPreferenceTypes = Object.freeze({
  Boolean: "boolean",
  Choice: "choice",
  Number: "number",
  Secret: "secret",
  Text: "text"
});

var EditorKinds = Object.freeze({
  Graphical: "graphical",
  Terminal: "terminal"
});

var HeyOpenTargets = Object.freeze({
  Terminal: "terminal",
  Web: "web"
});

var UndoActions = Object.freeze({
  Prefix: "undo:"
});

var ResultMetadataKeys = Object.freeze({
  Address: "address",
  Assignment: "assignment",
  CatalogResultId: "catalogResultId",
  Column: "column",
  CompletionText: "completionText",
  ExactAlias: "exactAlias",
  ExtensionSearchLease: "extensionSearchLease",
  ExtensionSearchProvider: "extensionSearchProvider",
  IsDirectory: "isDirectory",
  Key: "key",
  KeyColumn: "keyColumn",
  KeyLine: "keyLine",
  Keybinding: "keybinding",
  Line: "line",
  MenuId: "menuId",
  MenuRoot: "menuRoot",
  MonitorName: "monitorName",
  NativeRoute: "nativeRoute",
  OmarchyChecked: "omarchyChecked",
  OmarchyCheckedCondition: "checked",
  OmarchyMenu: "omarchyMenu",
  OmarchyMenuItems: "omarchyMenuItems",
  OmarchyMenuPath: "omarchyMenuPath",
  OmarchyParent: "omarchyParent",
  OmarchyUnavailable: "omarchyUnavailable",
  OmarchyWhen: "when",
  Path: "path",
  Prompt: "prompt",
  ProviderId: "providerId",
  QuicklinkId: "quicklinkId",
  Section: "section",
  Source: "source",
  SourceGroup: "sourceGroup",
  ThemeCurrent: "themeCurrent",
  ThemeName: "themeName",
  ThemePreview: "themePreview",
  Value: "value",
  ValueColumn: "valueColumn",
  ValueLine: "valueLine",
  Workspace: "workspace",
  WorkspaceId: "workspaceId",
  WorkspaceKind: "workspaceKind",
  WorkspaceName: "workspaceName"
});

var ResultSectionIds = Object.freeze({
  Assistant: "assistant",
  Bookmarks: "bookmarks",
  Fallback: "fallback",
  HerdrAgents: "herdr-agents",
  HeyFallback: "hey-fallback",
  Omarchy: "omarchy",
  OmarchyMenu: "omarchy-menu",
  RecentFrequent: "recent-frequent",
  SavedSearches: "saved-searches",
  TopMatch: "top-match"
});

var PngFormat = Object.freeze({
  PngDataUrlPrefix: "data:image/png;base64,"
});

var FileExtensions = Object.freeze({
  Desktop: ".desktop",
  Markdown: ".md",
  Pdf: ".pdf",
  Service: ".service",
  Timer: ".timer"
});

var AiOutputActions = Object.freeze({
  Copy: "copy",
  Open: "open",
  Save: "save"
});

var CommandDeckIdentity = Object.freeze({
  PluginId: "local.commanddeck"
});

var WorkspacePreviewModes = Object.freeze({
  Layout: "layout",
  Off: "off",
  Snapshots: "snapshots"
});

var WorkspaceIdentityKinds = Object.freeze({
  Ordinary: "ordinary",
  Special: "special"
});

var DisplaySizingPersistence = Object.freeze({
  LegacyPercentPrefix: "legacy-v1:",
  LegacyProfile: "legacy-v1",
  LogicalProfile: "logical-v1",
  ProfileFileName: "display-sizing"
});

var AgentQueryPrefixes = Object.freeze({
  Claude: "claude:",
  Codex: "codex:",
  Cursor: "cursor:",
  Grok: "grok:",
  LegacyCodex: "codex "
});

var AgentResultIds = Object.freeze({
  Login: "agent:login"
});

var ActionArgumentNames = Object.freeze({
  Alias: "alias",
  AppUrl: "appUrl",
  Argv: "argv",
  AttachmentKind: "attachmentKind",
  BackendId: "backendId",
  BoxId: "boxId",
  Change: "change",
  Column: "column",
  Command: "command",
  Confirm: "confirm",
  Dispatch: "dispatch",
  Entry: "entry",
  FilterId: "filterId",
  InputPrefix: "input:",
  Key: "key",
  Line: "line",
  ModelId: "modelId",
  NewInstance: "newInstance",
  Page: "page",
  Path: "path",
  PostingId: "postingId",
  Prompt: "prompt",
  ProviderId: "providerId",
  Query: "query",
  ResultId: "resultId",
  SettingId: "settingId",
  ShortcutChord: "shortcutChord",
  ShortcutCommand: "shortcutCommand",
  ShortcutDescription: "shortcutDescription",
  ShortcutId: "shortcutId",
  TargetId: "targetId",
  TargetKind: "targetKind",
  Template: "template",
  Terminal: "terminal",
  Text: "text",
  TopicId: "topicId",
  Url: "url",
  UrlTemplate: "urlTemplate",
  WorkflowId: "workflowId",
  WorkingDirectory: "workingDirectory"
});

var ShortcutStatuses = Object.freeze({
  Configured: "configured",
  NotConfigured: "not-configured",
  Unavailable: "unavailable"
});

var SettingIds = Object.freeze({
  AiFeatures: "ai.features",
  AssistantAccount: "ai.assistant.account",
  AssistantDiagnostics: "ai.assistant.diagnostics",
  AssistantGrants: "ai.assistant.grants",
  AssistantLimits: "ai.assistant.limits",
  AssistantModel: "ai.assistant.model",
  AssistantTrust: "ai.assistant.trust",
  Closing: "customization.closing",
  Colors: "customization.colors",
  Data: "customization.data",
  DesktopShortcuts: "shortcuts.desktop",
  Diagnostics: "diagnostics.status",
  DisplaySize: "customization.display",
  Editors: "editors.editors",
  ExcludedFolders: "search.exclusions",
  Favorites: "customization.favorites",
  FileSearch: "search.files",
  FilterAliases: "filters.aliases",
  HeyMail: "search.hey",
  HiddenItems: "customization.hidden",
  IndexedFolders: "search.folders",
  InterfaceFont: "customization.font",
  Layout: "customization.layout",
  PromptTemplates: "ai.quick.templates",
  QuickAnswerProviders: "ai.quick.providers",
  QuickAnswerSelection: "ai.quick.selection",
  Quicklinks: "search.quicklinks",
  Reset: "customization.reset",
  SavedSearches: "filters.saved",
  SearchBehavior: "search.behavior",
  SearchSources: "search.sources",
  Shortcuts: "shortcuts.shortcuts",
  Transparency: "customization.transparency"
});

var AiAdapterKinds = Object.freeze({
  Ollama: "ollama",
  OpenAiChatCompletions: "openai-chat-completions"
});

var AiCredentialKinds = Object.freeze({
  Environment: "environment",
  None: "none",
  Systemd: "systemd"
});

var AiLocality = Object.freeze({
  Local: "local",
  Remote: "remote"
});

var AiHealthStates = Object.freeze({
  Checking: "checking",
  Configured: "configured",
  Disabled: "disabled",
  Ready: "ready",
  Unavailable: "unavailable"
});

var AiSelectionStates = Object.freeze({
  Disabled: "disabled",
  Ready: "ready",
  Unavailable: "unavailable",
  Unknown: "unknown"
});

var AiAttachmentKinds = Object.freeze({
  File: "file",
  Result: "result",
  Text: "text"
});

var AiGenerationOutcomes = Object.freeze({
  Cancelled: "cancelled",
  Completed: "completed",
  Failed: "failed"
});

var AiErrorCategories = Object.freeze({
  Authentication: "authentication",
  Busy: "busy",
  Cancelled: "cancelled",
  Conflict: "conflict",
  ContextLimit: "context-limit",
  CredentialMissing: "credential-missing",
  DigestMismatch: "digest-mismatch",
  Disabled: "disabled",
  Internal: "internal",
  InvalidConfiguration: "invalid-config",
  MalformedResponse: "malformed-response",
  Network: "network",
  NotFound: "not-found",
  Permission: "permission",
  PersistenceFailed: "persistence-failed",
  PolicyDenied: "policy-denied",
  RateLimited: "rate-limited",
  RedirectRejected: "redirect-rejected",
  ResponseTooLarge: "response-too-large",
  SaveConflict: "save-conflict",
  StalePreflight: "stale-preflight",
  Timeout: "timeout",
  Unavailable: "unavailable",
  Unsupported: "unsupported",
  UnsupportedProviderOutput: "unsupported-provider-output"
});

var AiProviderSettingsSources = Object.freeze({
  LegacyConfiguration: "legacy-configuration",
  ManagedDocument: "managed-document"
});

var AiProviderTestOutcomes = Object.freeze({
  Empty: "empty",
  Failed: "failed",
  Models: "models",
  Unsupported: "unsupported"
});

var AgentBackendIds = Object.freeze({
  ClaudeCode: "claude.local",
  Codex: "codex.local",
  Cursor: "cursor.local",
  Grok: "grok.local"
});

var AgentBackendKinds = Object.freeze({
  AnswerOnly: "answer-only",
  ClaudeCodeCli: "claude-code-cli",
  CodexAppServer: "codex-app-server",
  CursorCli: "cursor-cli",
  GrokCli: "grok-cli"
});

var AgentTrustDurations = Object.freeze({
  OneHour: "one-hour",
  UntilDowngrade: "until-downgrade"
});

var AgentContextPolicies = Object.freeze({
  ApprovedFolders: "approved-folders",
  AskEveryAccess: "ask-every-access"
});

var AgentAuthenticationStates = Object.freeze({
  Authenticated: "authenticated",
  Failed: "failed",
  NotApplicable: "not-applicable",
  Pending: "pending",
  Unauthenticated: "unauthenticated"
});

var AgentHealthStates = Object.freeze({
  Configured: "configured",
  Disabled: "disabled",
  Incompatible: "incompatible",
  Ready: "ready",
  Starting: "starting",
  Unavailable: "unavailable"
});

var AgentLoginMethods = Object.freeze({
  ApiKey: "api-key",
  Browser: "browser",
  DeviceCode: "device-code"
});

var AgentConversationStates = Object.freeze({
  Cancelled: "cancelled",
  Completed: "completed",
  Failed: "failed",
  Idle: "idle",
  Running: "running",
  Waiting: "waiting"
});

var AgentTurnOutcomes = Object.freeze({
  Cancelled: "cancelled",
  Completed: "completed",
  Failed: "failed"
});

var AgentEventKinds = Object.freeze({
  Done: "done",
  Reasoning: "reasoning",
  Request: "request",
  Status: "status",
  Text: "text",
  Tool: "tool",
  Usage: "usage"
});

var AgentPendingRequestKinds = Object.freeze({
  Action: "action",
  Command: "command",
  Context: "context",
  Question: "question"
});

var AgentRequestDecisions = Object.freeze({
  Allow: "allow",
  AllowAlways: "allow-always",
  AllowFolder: "allow-folder",
  CancelTurn: "cancel-turn",
  Deny: "deny"
});

var AgentGrantStates = Object.freeze({
  Active: "active",
  Revoked: "revoked",
  Stale: "stale"
});

var AgentTranscriptRoles = Object.freeze({
  Assistant: "assistant",
  User: "user"
});

var AgentPreferenceFields = Object.freeze({
  AurEnabled: "aurEnabled",
  BackendId: "backendId",
  ContextPolicy: "contextPolicy",
  ConversationTtlMinutes: "conversationTtlMinutes",
  Enabled: "enabled",
  LoopbackPreflightProviderId: "loopbackPreflightProviderId",
  ModelId: "modelId",
  ReasoningEffort: "reasoningEffort",
  ShowHiddenModels: "showHiddenModels",
  TrustDuration: "trustDuration",
  TrustLeaseExpiresUnixMilliseconds: "trustLeaseExpiresUnixMilliseconds",
  TrustLevel: "trustLevel",
  TurnTimeoutMinutes: "turnTimeoutMinutes",
  UseCodexConfiguration: "useCodexConfiguration",
  WebSearchEnabled: "webSearchEnabled"
});

var SourcePreferenceFields = Object.freeze({
  EnabledInSearch: "enabledInSearch",
  EnabledOnHome: "enabledOnHome",
  Position: "position",
  SourceId: "sourceId"
});

var DisplaySizeLimits = Object.freeze({
  MaximumPercent: 150,
  MinimumPercent: 75,
  StepPercent: 5
});

var PanelLayoutLimits = Object.freeze({
  MaximumPercent: 140,
  MinimumPercent: 80,
  StepPercent: 5
});

var QuicklinkValidator = Object.freeze({
  MaximumIconCharacters: 256,
  MaximumTemplateCharacters: 2048,
  MaximumTitleCharacters: 64
});

var SettingsEntries = Object.freeze({
  AiFeatures: {"id":"ai.features","page":"ai","section":"","title":"AI features","breadcrumb":"AI","keywords":"ai features master switch disable all assistant quick answers direct providers templates off"},
  AssistantAccount: {"id":"ai.assistant.account","page":"ai","section":"assistant","title":"Account","breadcrumb":"AI \u203A Assistant","keywords":"assistant enable account sign-in status sign in out login logout authentication codex claude cursor grok backend"},
  AssistantDiagnostics: {"id":"ai.assistant.diagnostics","page":"ai","section":"assistant","title":"Diagnostics","breadcrumb":"AI \u203A Assistant","keywords":"assistant codex diagnostics status package helper sandbox warnings"},
  AssistantGrants: {"id":"ai.assistant.grants","page":"ai","section":"assistant","title":"Grants","breadcrumb":"AI \u203A Assistant","keywords":"assistant codex grants revoke all remembered authority permissions"},
  AssistantLimits: {"id":"ai.assistant.limits","page":"ai","section":"assistant","title":"Limits","breadcrumb":"AI \u203A Assistant","keywords":"assistant codex conversation retention turn timeout duration"},
  AssistantModel: {"id":"ai.assistant.model","page":"ai","section":"assistant","title":"Model","breadcrumb":"AI \u203A Assistant","keywords":"assistant codex claude cursor grok backend model reasoning effort refresh hidden"},
  AssistantTrust: {"id":"ai.assistant.trust","page":"ai","section":"assistant","title":"Trust and context","breadcrumb":"AI \u203A Assistant","keywords":"assistant codex trust level context policy approved folders ask every access web search unrestricted permission sandbox"},
  Closing: {"id":"customization.closing","page":"customization","section":"","title":"Closing and reopening","breadcrumb":"Customization","keywords":"customization escape close reopen keep last search home root timeout"},
  Colors: {"id":"customization.colors","page":"customization","section":"","title":"Colors","breadcrumb":"Customization","keywords":"customization colors colours theme omarchy commanddeck palette accent background text override"},
  Data: {"id":"customization.data","page":"customization","section":"","title":"Data","breadcrumb":"Customization","keywords":"customization data query history remember searches learn ranking usage export backup privacy"},
  DesktopShortcuts: {"id":"shortcuts.desktop","page":"shortcuts","section":"","title":"Desktop","breadcrumb":"Shortcuts","keywords":"shortcuts desktop hyprland keyboard hotkeys bindings chords conflicts key window launcher"},
  Diagnostics: {"id":"diagnostics.status","page":"diagnostics","section":"","title":"Status and timings","breadcrumb":"Diagnostics","keywords":"diagnostics debug info copy report bug version socket daemon process started index catalog database search timings slow latency providers timeout"},
  DisplaySize: {"id":"customization.display","page":"customization","section":"","title":"Display size","breadcrumb":"Customization","keywords":"customization display size scale zoom percent larger smaller screen match recommended previous"},
  Editors: {"id":"editors.editors","page":"editors","section":"","title":"File opening","breadcrumb":"Editors","keywords":"editors preferred graphical terminal executable arguments"},
  ExcludedFolders: {"id":"search.exclusions","page":"search","section":"","title":"Excluded folders","breadcrumb":"Search","keywords":"search excluded folders exclude ignore skip hide noise cache caches packages containers podman docker cargo nuget trash built-in"},
  Favorites: {"id":"customization.favorites","page":"customization","section":"","title":"Favorites and aliases","breadcrumb":"Customization","keywords":"customization favorites aliases bookmarks order unavailable remove"},
  FileSearch: {"id":"search.files","page":"search","section":"","title":"File search","breadcrumb":"Search","keywords":"search home folder only indexed files configuration"},
  FilterAliases: {"id":"filters.aliases","page":"filters","section":"","title":"Filter aliases","breadcrumb":"Filters","keywords":"filters aliases tokens add remove"},
  HeyMail: {"id":"search.hey","page":"search","section":"","title":"HEY mail","breadcrumb":"Search","keywords":"hey mail email threads open web app terminal tui"},
  HiddenItems: {"id":"customization.hidden","page":"customization","section":"","title":"Hidden items","breadcrumb":"Customization","keywords":"customization hidden items hide restore don\u0027t show unavailable"},
  IndexedFolders: {"id":"search.folders","page":"search","section":"","title":"Indexed folders","breadcrumb":"Search","keywords":"search indexed folders roots path add remove disable enable configuration missing folder"},
  InterfaceFont: {"id":"customization.font","page":"customization","section":"","title":"Appearance","breadcrumb":"Customization","keywords":"customization appearance interface font typeface monospace sans mono shell"},
  Layout: {"id":"customization.layout","page":"customization","section":"","title":"Layout","breadcrumb":"Customization","keywords":"customization layout width height panel percent reset compact dense rows one line badges footer shortcuts preview pane details home quick filters"},
  PromptTemplates: {"id":"ai.quick.templates","page":"ai","section":"quick","title":"Prompt templates","breadcrumb":"AI \u203A Quick answers","keywords":"ai providers prompt templates system user input new edit delete"},
  QuickAnswerProviders: {"id":"ai.quick.providers","page":"ai","section":"quick","title":"Providers","breadcrumb":"AI \u203A Quick answers","keywords":"ai quick answers providers direct enable ollama openai grok xai endpoint api key credential model provider add edit remove test"},
  QuickAnswerSelection: {"id":"ai.quick.selection","page":"ai","section":"quick","title":"Selected provider and model","breadcrumb":"AI \u203A Quick answers","keywords":"ai providers model refresh selection save selected active"},
  Quicklinks: {"id":"search.quicklinks","page":"search","section":"","title":"Quicklinks","breadcrumb":"Search","keywords":"quicklinks web searches urls templates aliases icons add edit remove disable enable"},
  Reset: {"id":"customization.reset","page":"customization","section":"","title":"Reset","breadcrumb":"Customization","keywords":"customization reset defaults"},
  SavedSearches: {"id":"filters.saved","page":"filters","section":"","title":"Saved searches","breadcrumb":"Filters","keywords":"filters saved searches name shortcut home run edit delete"},
  SearchBehavior: {"id":"search.behavior","page":"search","section":"","title":"Behavior","breadcrumb":"Search","keywords":"search inline calculator arithmetic dates days weeks top matches ranking best grouped sections web fallback hide after opening item close copying reduce motion animation workspace layout previews snapshots"},
  SearchSources: {"id":"search.sources","page":"search","section":"","title":"Search sources","breadcrumb":"Search","keywords":"search sources extensions install packages applications files windows workspaces commands quicklinks clipboard snippets home order drag reorder checkbox keyboard"},
  Shortcuts: {"id":"shortcuts.shortcuts","page":"shortcuts","section":"","title":"CommandDeck","breadcrumb":"Shortcuts","keywords":"shortcuts keyboard hotkeys clipboard history clip paste"},
  Transparency: {"id":"customization.transparency","page":"customization","section":"","title":"Transparency","breadcrumb":"Customization","keywords":"customization transparent background opacity amount wallpaper"}
});

var OptionClipboardHistoryMaximumEntries = Object.freeze({
  Maximum: 1000,
  Minimum: 10
});

var OptionClipboardHistoryRetentionHours = Object.freeze({
  Maximum: 8760,
  Minimum: 1
});

var OptionClipboardHistoryQuotaMiB = Object.freeze({
  Maximum: 1024,
  Minimum: 64
});
