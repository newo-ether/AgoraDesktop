# Native UI naming

## Behavior and compatibility

The Avalonia application renders native controls. Matching browser or Android
appearance does not make a control part of the web server. Keep names used by
automation, resources, settings, wire fields, storage, deep links and browser
assets stable. This migration changes CLR type names including public controls.
External code compiled against the desktop assembly must update and rebuild.
The standalone application does not ship a second set of legacy wrappers.

## Integration

Use a role name inside Chat or Media. Use Material for reusable design controls.
Reserve WebUi for the actual browser client, server or their settings. WebSearch
denotes the network search feature. References to browser motion and layout
belong in comments. Update XAML type names, selectors, registered properties,
generic types, tests and source links as one change. Keep x:Name unchanged.

## Migration index

| Previous CLR type | Native type |
| --- | --- |
| WebAssistantActions | AssistantActionRow |
| WebAttachmentImage | AttachmentPreviewImage |
| WebAttachmentViewer | AttachmentViewer |
| WebBranchSelector | BranchSelector |
| WebChatFrameTransition | ChatFrameTransition |
| WebChatIcons | ChatIcons |
| WebCircularProgress | MaterialCircularProgress |
| WebComposerAttachmentTile | ComposerAttachmentTile |
| WebComposerQueue | ComposerQueue |
| WebComposerTravel | ComposerTransition |
| WebContextBar | ContextUsageBar |
| WebContextMenu | ContextUsageMenu |
| WebConversationCover | ConversationCover |
| WebConversationRow | ConversationRow |
| WebConversationSearchBar | ConversationSearchBar |
| WebCrossfade | ContentCrossfade |
| WebCrossfadeText | CrossfadeText |
| WebDrawerEntry | DrawerListEntry |
| WebDrawerList | DrawerList |
| WebIcon | MaterialIcon |
| WebInfoGroup | MessageInfoGroup |
| WebInfoItem | MessageInfoItem |
| WebInteractionAppearance | InteractionAppearance |
| WebInteractionCard | InteractionCardPanel |
| WebInteractionPages | InteractionPages |
| WebMenuItem | MaterialMenuItem |
| WebMessageEntrance | MessageEntrance |
| WebMessagePagePaint | MessagePagePaint |
| WebMessagePageProgress | MessagePageProgress |
| WebMessagePages | MessagePages |
| WebMessageScroll | MessageScrollController |
| WebModelSlot | ComposerModelSlot |
| WebMoreMenu | MaterialMoreMenu |
| WebOutlinedField | MaterialOutlinedField |
| WebOverlayScrollBar | OverlayScrollBar |
| WebPageDialog | MaterialPageDialog |
| WebRangeSlider | MaterialRangeSlider |
| WebRetryActivity | RetryActivity |
| WebSearchMatch | TextSearchMatch |
| WebSearchText | SearchableTextBlock |
| WebSegmentAppearance | SegmentAppearance |
| WebSnackbar | MaterialSnackbar |
| WebSummaryFade | SummaryFade |
| WebTimelineSurface | TimelineSurface |
| WebTitleCapsule | ChatTitleCapsule |
| WebToolCapsule | ToolCapsule |
| WebToolsRow | ComposerToolsRow |
| WebTopBarTransition | TopBarTransition |
| WebTopBlur | TopBarBlur |
| WebTouchFeedback | TouchFeedback |
| WebUserMessage | UserMessagePanel |
| WebVideoPlayer | AttachmentVideoPlayer |

## Acceptance

Build both the application and its UI tests. Exercise the real window with
the isolated test profile. Check menu focus, keyboard dismissal, chat and
composer transitions, attachment previews and context refresh. Verify that
the browser assets and the protocol are unchanged.
