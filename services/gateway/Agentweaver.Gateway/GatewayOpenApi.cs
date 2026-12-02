using System.Text.Json;
using System.Text.RegularExpressions;
using Agentweaver.Abstractions;

namespace Agentweaver.Gateway;

/// <summary>Builds and validates the public OpenAPI document from the Gateway route catalog.</summary>
internal static partial class GatewayOpenApi
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ReasoningEffortValues = ModelReasoningEfforts.SupportedValues.ToArray();

    private sealed record OperationContract(
        string? RequestSchema,
        string? ResponseSchema,
        string[] SuccessStatuses);

    private static readonly IReadOnlyDictionary<string, OperationContract> OperationContracts =
        new Dictionary<string, OperationContract>(StringComparer.Ordinal)
        {
            ["listProjects"] = C(null, "ProjectSummaryList", "200"),
            ["readIssueSync"] = C(null, "IssueSyncProject", "200"),
            ["configureIssueSync"] = C("ConfigureIssueSyncRequest", "IssueSyncProject", "200"),
            ["createIssueSyncGrant"] = C("CreateIssueSyncGrant", "IssueSyncGrantReceipt", "200"),
            ["readIssueSyncGrant"] = C(null, "IssueSyncGrantReceipt", "200"),
            ["revokeIssueSyncGrant"] = C(null, "IssueSyncGrantRevocation", "200"),
            ["listUserNotifications"] = C(null, "UserNotificationPage", "200"),
            ["dismissUserNotification"] = C(null, null, "204"),
            ["createProject"] = C("CreateProjectRequest", "ProjectSummary", "201"),
            ["createP1InvocationSetup"] = C(null, "P1ProjectSetupReceipt", "200"),
            ["readP1InvocationSetup"] = C(null, "P1ProjectSetupReceipt", "200"),
            ["getProject"] = C(null, "ProjectSummary", "200"),
            ["updateProject"] = C("UpdateProjectRequest", "ProjectSummary", "200"),
            ["listProjectRoleAssignments"] = C(null, "ProjectRoleAssignmentList", "200"),
            ["readProjectSetupAuthorityAudit"] = C(null, "ProjectSetupAuthorityAuditRead", "200"),
            ["assignProjectRole"] = C("AssignProjectRoleRequest", "ProjectRoleAssignment", "201"),
            ["revokeProjectRoleAssignment"] = C(null, "ProjectRoleAssignment", "200"),
            ["getProjectConfiguration"] = C(null, "VersionedProjectConfiguration", "200"),
            ["getProjectAgentHistory"] = C(null, "ProjectAgentHistoryResponse", "200"),
            ["updateProjectConfiguration"] = C("UpdateProjectConfigurationRequest", "UpdateProjectConfigurationResponse", "200"),
            ["getProjectConfigurationChoices"] = C(null, "ProjectConfigurationChoices", "200"),
            ["getHostedModelReasoningCatalog"] = C(null, "HostedModelReasoningCatalogV1", "200"),
            // Casting contracts mirror Projects, including draft and configuration revision fences.
            ["createProjectCastingProposal"] = C("CreateProjectCastingProposalRequest", "ProjectCastingProposal", "201"),
            ["createScenarioProjectCastingProposal"] = C("CreateScenarioProjectCastingProposalRequest", "ProjectCastingProposal", "201"),
            ["createManualProjectCastingProposal"] = C("CreateManualProjectCastingProposalRequest", "ProjectCastingProposal", "201"),
            ["listProjectCastingProposals"] = C(null, "ProjectCastingProposalList", "200"),
            ["getProjectCastingProposal"] = C(null, "ProjectCastingProposal", "200"),
            ["updateProjectCastingProposal"] = C("UpdateProjectCastingProposalRequest", "ProjectCastingProposal", "200"),
            ["updateProjectCastingProposalMemberRole"] = C("UpdateProjectCastingProposalMemberRoleRequest", "ProjectCastingProposal", "200"),
            ["confirmProjectCastingProposal"] = C("TransitionProjectCastingProposalRequest", "ProjectCastingProposal", "200"),
            ["rejectProjectCastingProposal"] = C("TransitionProjectCastingProposalRequest", "ProjectCastingProposal", "200"),
            ["exportProjectCasting"] = C(null, "ProjectCastingTransfer", "200"),
            ["exportProjectAgentSuite"] = C(null, "ProjectAgentSuiteExport", "200"),
            ["importProjectCasting"] = C("ImportProjectCastingTransferRequest", "ProjectCastingProposal", "201"),
            ["listProjectCastingUniverses"] = C(null, "ProjectCastingUniverseList", "200"),
            ["formulateCastingProposal"] = C("FormulateCastingProposalRequest", "ProjectCastingProposal", "200"),
            ["analyzeCastingProposal"] = C("AnalyzeCastingProposalRequest", "ProjectCastingProposal", "200"),
            ["listProjectCastingTemplates"] = C(null, "ProjectCastingTemplateList", "200"),
            ["listProjectCastingRoles"] = C(null, "ProjectCastingRoleList", "200"),
            ["listMarketplaceDefinitions"] = C(null, "SkillMarketplaceDefinitionList", "200"),
            ["listMarketplaceSources"] = C(null, "MarketplaceSourceList", "200"),
            ["createMarketplaceSource"] = C("CreateMarketplaceSourceRequest", "MarketplaceSource", "201"),
            ["updateMarketplaceSource"] = C("UpdateMarketplaceSourceRequest", "MarketplaceSource", "200"),
            ["removeMarketplaceSource"] = C(null, "MarketplaceSource", "200"),
            ["browseMarketplaceSource"] = C(null, "MarketplaceBrowsePage", "200"),
            ["previewMarketplaceSkill"] = C("MarketplaceSkillPreviewRequest", "MarketplaceSkillContentPreview", "200"),
            ["importMarketplaceSkill"] = C("MarketplaceSkillImportRequest", "SkillContentImportReceipt", "200"),
            ["previewSkillContent"] = C("PreviewSkillContentRequest", "SkillContentPreview", "200"),
        ["packageSkillContent"] = C("PackageSkillContentRequest", "SkillContentPackageResult", "200"),
        ["revokeProjectSkillRevision"] = C("RevokeSkillRevisionRequest", null, "204"),
            ["readProjectSkillTrust"] = C(null, "SkillTrustProjection", "200"),
            ["importProjectSkill"] = C("ImportSkillContentRequest", "SkillContentImportReceipt", "200"),
            ["updateProjectSkillAssignment"] = C("UpdateSkillAssignmentRequest", "VersionedProjectConfiguration", "200"),
            ["listProjectSkillInventory"] = C(null, "ProjectSkillInventoryPage", "200"),
            ["readAcceptedRunSkillRefreshInputs"] = C(null, "AcceptedRunSkillRefreshInputsResponse", "200"),
            ["refreshAcceptedRunSkill"] = C("RefreshAcceptedRunSkillRequest", "AcceptedRunSkillRefreshReceipt", "200"),
            // 201 when a new casting proposal is staged; 200 when there is nothing to propose.
            ["importProjectAgentSuite"] = C("ImportProjectAgentSuiteRequest", "ProjectAgentSuiteImportResult", "200", "201"),
            ["getProjectAgentSuiteImport"] = C(null, "ProjectAgentSuiteImport", "200"),
            ["getProjectAgentSuiteAgentPolicy"] = C(null, "ProjectAgentSuiteAgentPolicy", "200"),
            ["readProjectTeamSync"] = C(null, "ProjectTeamSyncStatusResponse", "200"),
            ["commitProjectTeamSync"] = C("ProjectTeamSyncCommitCommand", "ProjectTeamSyncCommitResponse", "200"),
            ["listWorkspaceRepositoryRefs"] = C(null, "SourceControlWorkspaceRefsPage", "200"),
            ["readWorkspaceRepositoryTree"] = C(null, "SourceControlWorkspaceTree", "200"),
            ["readWorkspaceRepositoryFile"] = C(null, "SourceControlWorkspaceFile", "200"),
            ["getAuthorizationContext"] = C(null, "ProjectAuthorizationContext", "200"),
            ["getAuthorizationTargetContext"] = C(null, "AuthorizationTargetContext", "200"),
            ["acceptRunSelection"] = C("AcceptRunSelectionRequest", "EffectiveRunSelection", "200"),
            ["getRunSelection"] = C(null, "EffectiveRunSelection", "200"),
            ["generateProjectWorkflow"] = C(
                "GenerateProjectWorkflowRequest", "WorkflowGenerationJobEnvelope", "202"),
            ["readProjectWorkflowGenerationJob"] = C(null, "WorkflowGenerationJobStatusEnvelope", "200"),
            ["readProjectWorkflowGenerationResult"] = C(null, "WorkflowGenerationJobResult", "200"),
            ["generateProjectWorkPlan"] = C(
                "GenerateProjectWorkPlanRequest", "WorkPlanGenerationJobEnvelope", "202"),
            ["readProjectWorkPlanGenerationJob"] = C(null, "WorkPlanGenerationJobEnvelope", "200"),
            ["readProjectWorkPlanGenerationResult"] = C(null, "WorkPlanGenerationJobResult", "200", "404"),
            ["getPlatformRuntimeDefaults"] = C(null, "VersionedPlatformRuntimeDefaults", "200"),
            ["updatePlatformRuntimeDefaults"] = C("UpdatePlatformRuntimeDefaultsRequest", "VersionedPlatformRuntimeDefaults", "200"),
            ["getPlatformComponents"] = C(null, "PlatformComponentReport", "200"),
            ["readPlatformNativeAcsPolicy"] = C(null, "NativeAcsPolicyReadResult", "200"),
            ["listPlatformGovernanceDecisions"] = C(null, "GovernanceDecisionHistoryPage", "200"),
            ["listPlatformNativeAcsPolicyRevisions"] = C(null, "NativeAcsPolicyRevisionPage", "200"),
            ["readPlatformNativeAcsPolicyRevision"] = C(null, "NativeAcsPolicyRevisionReadResult", "200"),
            ["listProjectNativeAcsPolicies"] = C(null, "NativeAcsPolicyScopePage", "200"),
            ["readProjectNativeAcsPolicy"] = C(null, "NativeAcsPolicyReadResult", "200"),
            ["listProjectGovernanceDecisions"] = C(null, "GovernanceDecisionHistoryPage", "200"),
            ["listProjectNativeAcsPolicyRevisions"] = C(null, "NativeAcsPolicyRevisionPage", "200"),
            ["readProjectNativeAcsPolicyRevision"] = C(null, "NativeAcsPolicyRevisionReadResult", "200"),
            ["validatePlatformNativeAcsPolicy"] = C(
                "NativeAcsPolicyValidationRequest", "NativeAcsPolicyValidationResponse", "200"),
            ["preflightPlatformNativeAcsPolicy"] = C(
                "PlatformNativeAcsPolicyInstallPreflightRequest",
                "PlatformNativeAcsPolicyInstallPreflightResponse",
                "200"),
            ["validateProjectNativeAcsPolicy"] = C(
                "NativeAcsPolicyValidationRequest", "NativeAcsPolicyValidationResponse", "200"),
            ["writeProjectNativeAcsPolicy"] = C(
                "NativeAcsPolicyWriteRequest", "NativeAcsPolicyWriteReceipt", "200"),
            ["createProjectNativeAcsPolicyBaselineApproval"] = C(
                "NativeAcsProjectPolicyBaselineApprovalRequest", "NativeAcsProjectPolicyBaselineReceipt", "200"),
            ["revokeProjectNativeAcsPolicyBaselineApproval"] = C(
                "NativeAcsProjectPolicyBaselineRevokeRequest", "NativeAcsProjectPolicyBaselineReceipt", "200"),
            ["writePlatformNativeAcsPolicy"] = C(
                "PlatformNativeAcsPolicyWriteRequest", "NativeAcsPolicyPreparationResponse", "200"),
            ["listPlatformByokProviderDrafts"] = C(null, "ModelProviderDraftPage", "200"),
            ["activatePlatformByokProviderDraft"] = C(
                "ActivatePlatformModelProviderRequest", "PlatformModelDefaultSwitchResult", "200"),
            ["deactivatePlatformByokProviderDraft"] = C(
                "DeactivatePlatformModelProviderRequest", "PlatformModelDefaultSwitchResult", "200"),
            ["readPlatformByokDeploymentBindings"] = C(null, "ByokDeploymentBindingSnapshot", "200"),
            ["readPlatformByokProviderDraft"] = C(null, "ModelProviderDraft", "200"),
            ["createPlatformByokProviderDraft"] = C("ModelProviderDraftPlatformCreateRequest", "ModelProviderDraft", "200"),
            ["updatePlatformByokProviderDraft"] = C("ModelProviderDraftSaveRequest", "ModelProviderDraft", "200"),
            ["removePlatformByokProvider"] = C(
                "ModelProviderRemovalRequest", "ModelProviderRemovalResponse", "202", "204"),
            ["listProjectByokProviderDrafts"] = C(null, "ModelProviderDraftPage", "200"),
            ["readProjectByokProviderDraft"] = C(null, "ModelProviderDraft", "200"),
            ["createProjectByokProviderDraft"] = C("ModelProviderDraftProjectCreateRequest", "ModelProviderDraft", "200"),
            ["updateProjectByokProviderDraft"] = C("ModelProviderDraftSaveRequest", "ModelProviderDraft", "200"),
            ["removeProjectByokProvider"] = C(
                "ModelProviderRemovalRequest", "ModelProviderRemovalResponse", "202", "204"),
            ["readPlatformByokProviderCredential"] = C(null, "ModelProviderCredentialStatusResponse", "200"),
            ["setPlatformByokProviderCredential"] = C("ModelProviderCredentialPutRequest", "ModelProviderCredentialOperationResponse", "200"),
            ["readPlatformByokProviderCredentialOperation"] = C(null, "ModelProviderCredentialOperationStatusResponse", "200"),
            ["disablePlatformByokProviderCredential"] = C("ModelProviderCredentialDeleteRequest", "ModelProviderCredentialOperationResponse", "200"),
            ["readProjectByokProviderCredential"] = C(null, "ModelProviderCredentialStatusResponse", "200"),
            ["setProjectByokProviderCredential"] = C("ModelProviderCredentialPutRequest", "ModelProviderCredentialOperationResponse", "200"),
            ["readProjectByokProviderCredentialOperation"] = C(null, "ModelProviderCredentialOperationStatusResponse", "200"),
            ["disableProjectByokProviderCredential"] = C("ModelProviderCredentialDeleteRequest", "ModelProviderCredentialOperationResponse", "200"),
            ["listPlatformEgressDestinations"] = C(null, "PlatformEgressDestinationPage", "200"),
            ["pinSourceControlRepository"] = C("SourceControlRepositoryPinRequest", "SourceControlRepositoryPinView", "200", "202"),
            ["createSourceControlIssue"] = C("SourceControlIssueRequest", "SourceControlIssue", "200"),
            ["createSourceControlPullRequest"] = C("SourceControlPullRequestRequest", "SourceControlPullRequest", "200"),
            ["readSourceControlReviews"] = C(null, "SourceControlReviewList", "200"),
            ["prepareSourceControlWorkspace"] = C("PrepareSourceControlWorkspaceRequest", "SourceControlWorkspaceView", "202"),
            ["readSourceControlWorkspaceDiff"] = C("PrepareSourceControlWorkspaceRevisionRequest", "SourceControlWorkspaceDiffView", "200"),
            ["prepareSourceControlMergeIntent"] = C("PrepareSourceControlMergeIntentRequest", "SourceControlMergeApprovalView", "200", "202"),
            ["readSourceControlMergeIntent"] = C(null, "SourceControlMergeIntentView", "200"),
            ["executeSourceControlMergeIntent"] = C(null, "SourceControlMergeExecutionView", "200"),
            ["listChiefOfStaffConversations"] = C(null, "ChiefOfStaffConversationPage", "200"),
            ["bindChiefOfStaffConversation"] = C("BindChiefOfStaffConversationRequest", "ChiefOfStaffConversation", "200"),
            ["getChiefOfStaffConversation"] = C(null, "ChiefOfStaffConversation", "200"),
            ["listChiefOfStaffPriorities"] = C(null, "ChiefOfStaffPriorityList", "200"),
            ["createChiefOfStaffPriority"] = C("CreateChiefOfStaffPriorityRequest", "ChiefOfStaffPriority", "200", "201"),
            ["reorderChiefOfStaffPriorities"] = C("ReorderChiefOfStaffPrioritiesRequest", "ChiefOfStaffPriorityList", "200"),
            ["getChiefOfStaffPriority"] = C(null, "ChiefOfStaffPriority", "200"),
            ["updateChiefOfStaffPriority"] = C("UpdateChiefOfStaffPriorityRequest", "ChiefOfStaffPriority", "200"),
            ["addChiefOfStaffPriorityLink"] = C("AddChiefOfStaffPriorityLinkRequest", "ChiefOfStaffPriority", "200"),
            ["removeChiefOfStaffPriorityLink"] = C(null, "ChiefOfStaffPriority", "200"),
            ["captureSourceControlWorkspaceOutput"] = C("PrepareSourceControlWorkspaceRevisionRequest", "SourceControlOutputCaptureSummary", "200", "201"),
            ["listSourceControlOutputCaptures"] = C(null, "SourceControlOutputCapturePage", "200"),
            ["readSourceControlOutputCapture"] = C(null, "SourceControlOutputCaptureDetail", "200"),
            ["readSourceControlOutputCaptureDiff"] = C(null, "SourceControlOutputCaptureDiff", "200"),
            ["readSourceControlOutputCaptureFile"] = C(null, "SourceControlOutputFileContent", "200"),
            ["listProjectRuns"] = C(null, "ProjectRunPage", "200"),
            ["getProjectRunHistorySessions"] = C(null, "SessionTreeSnapshot", "200"),
            ["readRunEgress"] = C(null, "RunEgressPage", "200"),
            ["listProjectIssues"] = C(null, "ProjectIssuePage", "200"),
            ["listProjectPullRequests"] = C(null, "ProjectPullRequestPage", "200"),
            // Reporting contracts stay separate across the two data owners.
            ["readProjectMetrics"] = C(null, "ProjectMetrics", "200"),
            ["readProjectUsage"] = C(null, "ProjectUsage", "200"),
            ["searchProjectAzureRetailPrices"] = C(null, "AzureRetailPriceLookupResult", "200"),
            ["savePlatformManualRuntimeRateCard"] = C(
                "ManualRuntimeRateCardWriteRequest", "RuntimeRateCard", "200", "201"),
            ["savePlatformAzureRetailRuntimeRateCard"] = C(
                "AzureRetailRuntimeRateCardWriteRequest", "AzureRetailRuntimeRateCard", "200", "201"),
            ["acceptRunRoot"] = C("AcceptRootRequest", "AcceptedRoot", "201"),
            ["createProjectRun"] = C("CreateProjectRunRequest", "CreateProjectRunResponse", "201"),
            ["startProjectRun"] = C(null, "StartProjectRunResponse", "200"),
            ["cancelProjectRun"] = C("CancelProjectRunRequest", "CancelProjectRunResponse", "200"),
            ["sendProjectRunMessage"] = C("ProjectRunMessageRequest", "ProjectRunMessageReceipt", "200"),
            ["proposeOutcome"] = C("ProposeCoordinatorOutcomeRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["readRunStatus"] = C(null, "OwnerRunStatus", "200", "503"),
            ["recoverRun"] = C("RecoverRunExecutionRequest", "RunExecutionTransitionResult", "200", "202"),
            ["replaceRuntimeHost"] = C("RuntimeReplacementRequest", "RuntimeReplacementSummary", "200"),
            ["readRuntimeReplacement"] = C(null, "RuntimeReplacementSummary", "200"),
            ["proposeOutcomeSpec"] = C("ProposeCoordinatorOutcomeRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["selectWorkflow"] = C("SelectCoordinatorWorkflowRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["proposeWorkPlan"] = C("ProposeCoordinatorWorkPlanRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["reviseWorkPlan"] = C("ReviseCoordinatorWorkPlanRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["requestAssembly"] = C("RequestCoordinatorAssemblyRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["readDecisions"] = C(null, "CoordinatorDecisionStateView", "200"),
            ["readExecutionPlan"] = C(null, "CoordinationExecutionPlanSnapshot", "200"),
            ["readCheckpointRecoveryEvents"] = C(null, "CheckpointRecoveryEventPage", "200"),
            ["readSessionTree"] = C(null, "SessionTreeSnapshot", "200"),
            ["readSessionStatus"] = C(null, "SessionStatusSnapshot", "200", "503"),
            ["dispatchCoordinatorExecution"] = C(
                "MafExecutionDispatchRequest", "MafExecutionDispatchResponse", "200"),
            ["readRuntimeObservationV1"] = C(null, "RuntimeObservationV1", "200", "409", "503"),
            ["readRuntimeObservationV2"] = C(null, "RuntimeObservationV2", "200", "400", "409", "503"),
            ["reportTurnFailure"] = C("ReportRunFailureRequest", "RunExecutionTransitionResult", "200"),
            ["answerGate"] = C("AnswerCoordinatorGateRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["askQuestion"] = C("AskCoordinatorQuestionRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["askOutcomeQuestion"] = C("AskNextOutcomeClarifyingQuestionRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["requestApproval"] = C("RequestCoordinatorApprovalRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["acknowledgeGate"] = C("AcknowledgeCoordinatorGateRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["registerChild"] = C("RegisterChildRequest", "RegisteredChild", "201"),
            ["spawnSession"] = C("SpawnSessionRequest", "SpawnedSession", "202"),
            ["forkSession"] = C("CoordinationSessionForkRequest", "CoordinationSessionForkResult", "200", "201", "409"),
            ["detachSession"] = C("SessionTreeCommandRequest", "CoordinationTreeCommandResult", "200"),
            ["archiveChild"] = C("SessionTreeCommandRequest", "CoordinationTreeCommandResult", "200"),
            ["subscribeToIdle"] = C("SubscribeToIdleRequest", "IdleSubscriptionResult", "202"),
            ["steerSession"] = C("SteerSessionRequest", "CoordinationMessageResult", "200", "202"),
            ["approveGate"] = C("ResolveCoordinatorGateRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["rejectGate"] = C("ResolveCoordinatorGateRequest", "CoordinatorDecisionOperationResponse", "200"),
            ["sendMessage"] = C("CoordinationMessageRequest", "CoordinationMessageResult", "200", "202"),
            ["advanceTurnBoundary"] = C("TurnBoundaryRequest", "TurnBoundaryResult", "200"),
            ["completeTurn"] = C("FinishTurnRequest", "TurnBoundaryResult", "200"),
            ["readNotifications"] = C(null, "ParentNotificationList", "200"),
            ["acknowledgeNotification"] = C(null, null, "204"),
            ["acknowledgeMessage"] = C("AddressedMessageClaimFenceRequest", "MessageAdmissionReceipt", "200"),
            ["readPolicyEvaluation"] = C(null, "PolicyEvaluationReceiptView", "200"),
            ["validatePolicyEvaluationAdmission"] = C(null, "PolicyEvaluationReceiptAdmissionAcknowledgment", "200"),
            ["createKnowledgeRecord"] = C("CreateKnowledgeRecordRequest", "KnowledgeRecordWriteResult", "200", "201"),
            ["searchKnowledge"] = C(null, "KnowledgeRecordPage", "200"),
            ["searchProjectKnowledge"] = C(null, "ProjectKnowledgeRecordPage", "200"),
            ["readKnowledgeRecord"] = C(null, "KnowledgeRecord", "200"),
            ["updateKnowledgeRecord"] = C("UpdateKnowledgeRecordRequest", "KnowledgeRecordWriteResult", "200", "201"),
            ["restoreKnowledgeRecord"] = C("RestoreKnowledgeRecordRequest", "KnowledgeRecordWriteResult", "200", "201", "409"),
            ["approveKnowledgeDecision"] = C("ApproveKnowledgeDecisionRequest", "KnowledgeRecordWriteResult", "200", "201", "409"),
            ["exportKnowledgeRecords"] = C(null, "KnowledgeRecordTransferBundle", "200"),
            ["importKnowledgeRecords"] = C("KnowledgeRecordTransferBundle", "KnowledgeRecordImportResult", "200", "201", "400", "409", "413"),
            ["readKnowledgeRevisions"] = C(null, "KnowledgeRecordRevisionPage", "200"),
            ["promoteKnowledgeProposal"] = C("PromoteKnowledgeProposalRequest", "KnowledgeProposalPromotionResult", "200", "201"),
            ["rejectKnowledgeProposal"] = C("RejectKnowledgeProposalRequest", "KnowledgeRecordWriteResult", "200", "201"),
            ["compileKnowledgeContext"] = C(null, "MemoryContextCompilation", "200"),
            ["readSessionTurnContent"] = C(null, "SessionTurnContent", "200"),
            ["replayRunEvents"] = C(null, "SessionEventPage", "200"),
            ["replayProjectRunHistoryEvents"] = C(null, "SessionEventPage", "200"),
            ["streamRunEvents"] = C(null, "SessionEventPage", "200"),
            ["readRunUsage"] = C(null, "UsageRunTotals", "200"),
            ["listRemoteMcpConnections"] = C(null, "RemoteMcpConnectionDirectoryPage", "200"),
            ["listRunEnvironments"] = C(null, "EnvironmentRecoveryPageRun", "200"),
            ["readEnvironmentLifecycle"] = C(null, "EnvironmentLifecycleSnapshot", "200"),
            ["listEnvironmentWorkspaceVolumes"] = C(null, "EnvironmentRecoveryPageWorkspaceVolume", "200"),
            ["readEnvironmentWorkspaceVolume"] = C(null, "EnvironmentWorkspaceVolumeStatus", "200"),
            ["bindEnvironmentWorkspaceVolume"] = C(
                "EnvironmentWorkspaceVolumeTransitionRequest", "EnvironmentWorkspaceVolumeMutationStatus", "200", "202"),
            ["unbindEnvironmentWorkspaceVolume"] = C(
                "EnvironmentWorkspaceVolumeTransitionRequest", "EnvironmentWorkspaceVolumeMutationStatus", "200", "202"),
            ["releaseEnvironmentWorkspaceVolume"] = C(
                "EnvironmentWorkspaceVolumeTransitionRequest", "EnvironmentWorkspaceVolumeMutationStatus", "200", "202"),
            ["provisionEnvironmentSandbox"] = C(
                "EnvironmentSandboxProvisionRequest", "EnvironmentSandboxResult", "200", "202"),
            ["readEnvironmentSandbox"] = C(null, "EnvironmentSandboxResult", "200", "202"),
            ["abandonEnvironmentSandbox"] = C(
                "EnvironmentSandboxAbandonRequest", "EnvironmentSandboxResult", "200", "202"),
            ["reconcileEnvironmentSandbox"] = C(null, "EnvironmentSandboxResult", "200", "202"),
            ["readEnvironmentSandboxProviderAttempts"] = C(null, "SandboxProviderAttemptReadResponse", "200"),
            ["readEnvironmentSandboxLateResourceCleanups"] = C(null, "SandboxLateResourceCleanupReadResponse", "200"),
            ["readProjectBacklog"] = C(null, "BacklogGraph", "200"),
            ["captureBacklogTask"] = C("CaptureBacklogTaskRequest", "BacklogGraph", "200"),
            ["setAllProjectBacklogTasksReady"] = C("BacklogGraphRevisionRequest", "BacklogGraph", "200"),
            ["editBacklogTaskContent"] = C("EditBacklogTaskContentRequest", "BacklogGraph", "200"),
            ["setProjectBacklogTaskPosition"] = C("SetBacklogTaskPositionRequest", "BacklogGraph", "200"),
            ["setProjectBacklogTaskState"] = C("SetBacklogTaskStateRequest", "BacklogGraph", "200"),
            ["archiveProjectBacklogTask"] = C("BacklogTaskRevisionRequest", "BacklogGraph", "200"),
            ["deleteProjectBacklogTask"] = C("BacklogTaskRevisionRequest", "BacklogGraph", "200"),
            ["addProjectBacklogDependency"] = C("BacklogGraphRevisionRequest", "BacklogGraph", "200"),
            ["removeProjectBacklogDependency"] = C("BacklogGraphRevisionRequest", "BacklogGraph", "200"),
            ["claimBacklogTask"] = C("ClaimBacklogTaskRequest", "BacklogTaskClaimReceipt", "200"),
            ["previewBacklogWorkPlanPromotion"] = C(null, "BacklogWorkPlanPromotionPreview", "200"),
            ["promoteBacklogWorkPlan"] = C("PromoteBacklogWorkPlanRequest", "BacklogPlanPromotion", "200"),
        };

    /// <summary>Checks operation/schema coverage and returns the versioned API document.</summary>
    internal static object CreateDocument()
    {
        var schemas = CreateSchemas();
        ValidateSchemaReferences(schemas);
        var routes = GatewayRouteCatalog.Routes;
        if (routes.Select(route => route.OperationId).Distinct(StringComparer.Ordinal).Count() != routes.Length ||
            OperationContracts.Count != routes.Length)
            throw new InvalidOperationException("The OpenAPI operation contracts do not match the Gateway route catalog.");

        foreach (var route in routes)
        {
            var contract = GetContract(route);
            if (route.HasJsonBody != (contract.RequestSchema is not null))
                throw new InvalidOperationException(
                    $"The OpenAPI request schema for '{route.OperationId}' does not match its owner route.");
            if (contract.RequestSchema is { } requestSchema && !schemas.ContainsKey(requestSchema))
                throw new InvalidOperationException(
                    $"The OpenAPI request schema '{requestSchema}' for '{route.OperationId}' is missing.");
            if (contract.ResponseSchema is { } responseSchema && !schemas.ContainsKey(responseSchema))
                throw new InvalidOperationException(
                    $"The OpenAPI response schema '{responseSchema}' for '{route.OperationId}' is missing.");
        }

        var paths = routes
            .GroupBy(route => NormalizePath(route.PublicPath), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (object)group.ToDictionary(
                    route => route.Method.ToLowerInvariant(),
                    CreateOperation,
                    StringComparer.Ordinal),
                StringComparer.Ordinal);

        return new
        {
            openapi = "3.1.0",
            info = new
            {
                title = "Agentweaver Gateway API",
                version = "1.0.0",
                description =
                    "Versioned browser, CLI, and first-party MCP entry. Requests and responses are delegated " +
                    "to the named owner API; owner status codes and JSON bodies are preserved. A 202 response " +
                    "means accepted by the owner, not completed.",
            },
            paths,
            components = new
            {
                securitySchemes = new
                {
                    Bearer = new
                    {
                        type = "http",
                        scheme = "bearer",
                        bearerFormat = "JWT",
                        description = "Identity Broker access token for the Gateway audience.",
                    },
                },
                schemas,
            },
            security = new[] { new Dictionary<string, string[]> { ["Bearer"] = [] } },
        };
    }

    /// <summary>Creates path parameters, request bodies, and documented responses for one catalog route.</summary>
    private static object CreateOperation(GatewayRoute route)
    {
        var parameters = PathParameterRegex().Matches(route.PublicPath)
            .Select(match => (object)new
            {
                name = match.Groups["name"].Value,
                @in = "path",
                required = true,
                schema = route.OperationId == "readPlatformNativeAcsPolicyRevision" &&
                    match.Groups["name"].Value == "revision"
                    ? new
                    {
                        type = "string",
                        pattern = "^[1-9][0-9]{0,18}$",
                        description = "Canonical positive decimal Int64 value.",
                    }
                    : route.OperationId == "readCheckpointRecoveryEvents" &&
                      match.Groups["name"].Value == "operationId"
                        ? Uuid()
                        : PathParameterSchema(match.Groups["constraint"].Value),
            })
            .Concat(route.QueryParameters.Select(name => (object)new
            {
                name,
                @in = "query",
                required = IsRequiredQueryParameter(route.OperationId, name),
                schema = QuerySchema(route.OperationId, name),
            }))
            .ToArray();
        if (route.ForwardTenantSelector || route.RequiresTenantSelector)
            parameters = parameters.Append(new
            {
                name = "X-Agentweaver-Tenant",
                @in = "header",
                required = route.RequiresTenantSelector,
                schema = new { type = "string" },
            }).ToArray();
        if (route.OperationId is
            "setPlatformByokProviderCredential" or "setProjectByokProviderCredential")
            parameters = parameters.Concat(
            [
                new
                {
                    name = "If-Match",
                    @in = "header",
                    required = false,
                    description = "Expected provider revision for application/octet-stream credential uploads.",
                    schema = new { type = "string", pattern = "^\"?[1-9][0-9]{0,18}\"?$" },
                },
                new
                {
                    name = "Idempotency-Key",
                    @in = "header",
                    required = false,
                    description = "Operation UUID for application/octet-stream credential uploads.",
                    schema = Uuid(),
                },
            ]).ToArray();
        if (route.OperationId is
            "formulateCastingProposal" or "analyzeCastingProposal" or
            "generateProjectWorkflow" or "generateProjectWorkPlan")
            parameters = parameters.Append(new
            {
                name = "X-Agentweaver-Project-Authorization",
                @in = "header",
                required = true,
                description = "Unbound project-writer bearer used only for current Projects & Config write authority. Authorization remains the exact run-bound bearer used by Orchestrator.",
                schema = new { type = "string", pattern = "^Bearer .+$" },
            }).ToArray();
        if (!route.ForwardRequestHeaders.IsDefaultOrEmpty)
        {
            parameters = parameters.Concat(route.ForwardRequestHeaders.Select(name => (object)new
            {
                name,
                @in = "header",
                required = true,
                schema = new { type = "string", minLength = 64, maxLength = 256 },
            })).ToArray();
        }

        if (route.OperationId is
            "createProjectRun" or
            "cancelProjectRun" or
            "sendProjectRunMessage" or
            "createChiefOfStaffPriority" or
            "createKnowledgeRecord" or
            "updateKnowledgeRecord" or
            "restoreKnowledgeRecord" or
            "approveKnowledgeDecision" or
            "importKnowledgeRecords" or
            "promoteKnowledgeProposal" or
            "rejectKnowledgeProposal")
        {
            parameters = parameters.Append(new
            {
                name = "Idempotency-Key",
                @in = "header",
                required = true,
                schema = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = 128,
                    pattern = "^[A-Za-z0-9._:-]+$",
                },
            }).ToArray();
        }
        if (route.OperationId is "generateProjectWorkflow" or "generateProjectWorkPlan")
        {
            parameters = parameters.Append(new
            {
                name = "Idempotency-Key",
                @in = "header",
                required = true,
                schema = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = 256,
                    pattern = "^[\\x21-\\x7E]{1,256}$",
                },
            }).ToArray();
        }

        var contract = GetContract(route);
        var responses = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["default"] = new
            {
                description =
                    "Owner-defined status and response are passed through unchanged, including structured errors.",
            },
            ["401"] = ProblemResponse("The access token is missing, invalid, or expired."),
            ["403"] = ProblemResponse("The Gateway or owning service denied the request."),
            ["502"] = ProblemResponse("The owner is unavailable, redirected, or returned an invalid contract."),
            ["504"] = ProblemResponse("The finite owner request timed out."),
        };
        if (IsModelProviderDraftRoute(route.OperationId))
        {
            responses["401"] = DraftErrorResponse("The bearer token is missing, invalid, or expired.");
            responses["403"] = DraftErrorResponse("The caller lacks current authority for this Draft scope.");
            responses["502"] = DraftErrorResponse("Projects & Config is unavailable or returned an invalid response.");
            responses["504"] = DraftErrorResponse("The Projects & Config request timed out.");
        }
        if (route.OperationId == "readCheckpointRecoveryEvents")
        {
            responses["400"] = CoordinationReadErrorResponse("The operation ID, limit, or cursor is invalid.");
            responses["401"] = CoordinationReadErrorResponse("The caller is not authenticated.");
            responses["403"] = CoordinationReadErrorResponse("The caller lacks current run authority.");
            responses["404"] = CoordinationReadErrorResponse("The run, session, or recovery operation was not found.");
            responses["409"] = CoordinationReadErrorResponse("The recovery binding or event stream changed.");
            responses["502"] = CoordinationReadErrorResponse("Projects authority or selection is unavailable.");
            responses["503"] = CoordinationReadErrorResponse("The retained recovery events are unavailable or invalid.");
        }
        if (route.OperationId == "readExecutionPlan")
        {
            responses["404"] = CoordinationReadErrorResponse(
                "The coordinator, accepted plan, or selected session was not found.");
            responses["409"] = CoordinationReadErrorResponse(
                "The accepted selection is stale or the saved plan, checkpoint, or recovery projection is unavailable.");
        }
        if (route.OperationId == "readRunEgress")
        {
            responses["400"] = ProblemResponse("The run ID, limit, or cursor is invalid.");
            responses["401"] = ProblemResponse("The caller is not authenticated.");
            responses["403"] = ProblemResponse("The caller lacks current read authority or has conflicting token bindings.");
            responses["404"] = ProblemResponse("No unique visible run matched the supplied run ID.");
            responses["503"] = ProblemResponse("The authorization, coordination, or environment egress store is unavailable.");
        }
        if (route.OperationId == "getAuthorizationTargetContext")
        {
            responses.Remove("default");
            foreach (var status in new[] { "400", "401", "403", "502", "503", "504" })
                responses[status] = new
                {
                    description = "Static target-context error.",
                    content = new Dictionary<string, object>
                    {
                        ["application/problem+json"] = new { schema = Ref("AuthorizationTargetContextError") },
                    },
                    headers = new Dictionary<string, object>
                    {
                        ["Cache-Control"] = new { schema = new { type = "string", example = "no-store" } },
                        ["X-Content-Type-Options"] = new { schema = new { type = "string", example = "nosniff" } },
                    },
                };
        }
        foreach (var status in contract.SuccessStatuses)
        {
            responses[status] = status == "204"
                ? new { description = "The owning service completed the operation without a response body." }
                : route.IsRunEventStream
                    ? EventStreamResponse()
                    : route.OperationId == "readSourceControlOutputCaptureFile"
                    ? OutputFileResponse()
                    : JsonResponse(
                        Ref(contract.ResponseSchema
                            ?? throw new InvalidOperationException(
                                $"The OpenAPI response schema for '{route.OperationId}' is missing.")),
                        status == "202"
                            ? "Accepted by the owner; this does not mean the requested work is complete."
                            : "Owner response; returned by the owning service.",
                        (route.Owner == GatewayOwner.Environment && status is ("200" or "202")) ||
                        ((route.OperationId is "readRuntimeObservationV1" or "readRuntimeObservationV2" or
                         "readExecutionPlan" or "readCheckpointRecoveryEvents" or "readRunEgress" or
                         "getProjectConfigurationChoices" or
                        "getHostedModelReasoningCatalog" or "getProjectAgentHistory" or
                        "readProjectSetupAuthorityAudit" or "createP1InvocationSetup" or "readP1InvocationSetup" or
                        "searchProjectAzureRetailPrices" or "savePlatformManualRuntimeRateCard" or
                        "readProjectTeamSync" or "commitProjectTeamSync" or "readPlatformNativeAcsPolicy" or
                        "listPlatformNativeAcsPolicyRevisions" or "readPlatformNativeAcsPolicyRevision" or
                        "listPlatformGovernanceDecisions" or
                        "listProjectNativeAcsPolicies" or "readProjectNativeAcsPolicy" or
                        "listProjectNativeAcsPolicyRevisions" or "readProjectNativeAcsPolicyRevision" or
                        "listProjectGovernanceDecisions" or
                        "validatePlatformNativeAcsPolicy" or "preflightPlatformNativeAcsPolicy" or
                        "validateProjectNativeAcsPolicy" or
                        "writeProjectNativeAcsPolicy" or
                        "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval" or
                        "writePlatformNativeAcsPolicy" or
                        "readAcceptedRunSkillRefreshInputs" or "refreshAcceptedRunSkill" or
                        "readProjectWorkflowGenerationJob" or "readProjectWorkflowGenerationResult" or
                        "readProjectWorkPlanGenerationJob" or "readProjectWorkPlanGenerationResult" ||
                        route.OperationId is "getAuthorizationTargetContext" or
                            "readPlatformByokProviderCredential" or
                            "readPlatformByokProviderCredentialOperation" or
                            "readProjectByokProviderCredential" or
                            "readProjectByokProviderCredentialOperation" ||
                        IsModelProviderDraftRoute(route.OperationId)) && status is ("200" or "202")) ||
                        ((route.OperationId is "savePlatformManualRuntimeRateCard" or "savePlatformAzureRetailRuntimeRateCard") &&
                         status is "200" or "201")
                            ? new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                ["Cache-Control"] = new
                                {
                                    description = route.Owner == GatewayOwner.Environment
                                        ? "Environment recovery responses are not cacheable."
                                        : route.OperationId switch
                                        {
                                            "readExecutionPlan" =>
                                                "Execution-plan responses are not cacheable.",
                                            "readCheckpointRecoveryEvents" =>
                                                "Checkpoint recovery event responses are not cacheable.",
                                            "getAuthorizationTargetContext" =>
                                                "Target-context responses are not cacheable.",
                                            "getProjectAgentHistory" =>
                                                "Private project agent history responses are not cacheable.",
                                            "getProjectConfigurationChoices" =>
                                                "Project configuration choice responses are not cacheable.",
                                            "getHostedModelReasoningCatalog" =>
                                                "Hosted reasoning catalog responses are not cacheable.",
                                            "readProjectSetupAuthorityAudit" =>
                                                "Authority audit responses are not cacheable.",
                                            "createP1InvocationSetup" or "readP1InvocationSetup" =>
                                                "Privileged setup receipts are not cacheable.",
                                            "readProjectTeamSync" or "commitProjectTeamSync" =>
                                                "Private repository team-sync responses are not cacheable.",
                                            "searchProjectAzureRetailPrices" =>
                                                "Azure Retail price search responses are not cacheable.",
                                            "savePlatformManualRuntimeRateCard" =>
                                                "Manual runtime price-card responses are not cacheable.",
                                            "savePlatformAzureRetailRuntimeRateCard" =>
                                                "Azure Retail runtime price-card responses are not cacheable.",
                                            "readPlatformNativeAcsPolicy" or "validatePlatformNativeAcsPolicy" or
                                            "preflightPlatformNativeAcsPolicy" or
                                            "writePlatformNativeAcsPolicy" or "listPlatformNativeAcsPolicyRevisions" or
                                            "readPlatformNativeAcsPolicyRevision" or "listPlatformGovernanceDecisions" =>
                                                "Platform Policy responses are not cacheable.",
                                            "listProjectNativeAcsPolicies" or "readProjectNativeAcsPolicy" or
                                            "listProjectNativeAcsPolicyRevisions" or
                                            "readProjectNativeAcsPolicyRevision" or "validateProjectNativeAcsPolicy" or
                                            "writeProjectNativeAcsPolicy" or
                                            "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval" or
                                            "listProjectGovernanceDecisions" =>
                                                "Project Policy responses are not cacheable.",
                                            "readAcceptedRunSkillRefreshInputs" or "refreshAcceptedRunSkill" =>
                                                "Skill refresh responses are not cacheable.",
                                            _ when IsModelProviderDraftRoute(route.OperationId) =>
                                                "Provider Draft responses are not cacheable.",
                                            _ => "Runtime evidence responses are not cacheable.",
                                        },
                                    schema = new { type = "string", example = "no-store" },
                                },
                            }
                            : null);
        }
        if (route.OperationId == "dispatchCoordinatorExecution")
            responses["413"] = ProblemResponse("The dispatch request exceeds the 256 KiB body limit.");
        if (route.OperationId is "generateProjectWorkflow" or "generateProjectWorkPlan")
        {
            responses["202"] = JsonResponse(
                Ref(route.OperationId == "generateProjectWorkflow"
                    ? "WorkflowGenerationJobEnvelope" : "WorkPlanGenerationJobEnvelope"),
                "The owner accepted or reattached the generation job. This does not mean generation is complete.",
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["Cache-Control"] = new
                    {
                        description = "Generation job responses are not cacheable.",
                        schema = new { type = "string", example = "no-store" },
                    },
                    ["Location"] = new
                    {
                        description = "Public status URL for the accepted generation job.",
                        schema = new { type = "string", format = "uri-reference" },
                    },
                });
        }
        if (route.OperationId == "createProject")
            responses["503"] = ProblemResponse(
                "The creator Owner assignment is unavailable (role_assignment_unavailable); project and initial configuration creation are rolled back.");
        if (route.OperationId == "searchProjectAzureRetailPrices")
        {
            responses["400"] = ProblemResponse("The region and search query are missing, invalid, repeated, or unknown.");
            responses["503"] = ProblemResponse("Azure Retail pricing is unavailable.");
        }
        if (route.OperationId == "savePlatformManualRuntimeRateCard")
        {
            responses["400"] = ProblemResponse("The path keys, query string, or manual runtime price-card body are invalid.");
            responses["409"] = ProblemResponse("A different rate card or legacy row already exists at that ID and version.");
            responses["413"] = ProblemResponse("The request body exceeds the 65536-byte route limit.");
            responses["415"] = ProblemResponse("The request content type must be application/json.");
            responses["503"] = ProblemResponse("Rate-card authorization or storage is unavailable.");
        }
        if (route.OperationId == "savePlatformAzureRetailRuntimeRateCard")
        {
            responses["400"] = ProblemResponse("The path keys, query string, or Azure Retail runtime price-card body are invalid.");
            responses["409"] = ProblemResponse("The verified Azure Retail price changed or a different rate card or legacy row already exists at that ID and version.");
            responses["413"] = ProblemResponse("The request body exceeds the 65536-byte route limit.");
            responses["415"] = ProblemResponse("The request content type must be application/json.");
            responses["503"] = ProblemResponse("Azure Retail pricing or rate-card storage is unavailable.");
        }
        if (route.OperationId is "captureBacklogTask" or "editBacklogTaskContent" or
            "setAllProjectBacklogTasksReady" or "setProjectBacklogTaskPosition" or
            "setProjectBacklogTaskState" or "archiveProjectBacklogTask" or "deleteProjectBacklogTask" or
            "addProjectBacklogDependency" or "removeProjectBacklogDependency" or "claimBacklogTask" or
            "previewBacklogWorkPlanPromotion" or "promoteBacklogWorkPlan")
        {
            responses["400"] = JsonResponse(
                new { oneOf = new[] { Ref("BacklogIssues"), Ref("Problem") } },
                "Invalid backlog request or revision.");
            responses["409"] = JsonResponse(
                new { oneOf = new[] { Ref("BacklogIssues"), Ref("Problem") } },
                "Stale revision, blocked prerequisite, duplicate claim, or current owner conflict.");
            if (route.OperationId is "editBacklogTaskContent" or "setProjectBacklogTaskPosition" or
                "setProjectBacklogTaskState" or "archiveProjectBacklogTask" or "deleteProjectBacklogTask" or
                "addProjectBacklogDependency" or
                "removeProjectBacklogDependency" or "claimBacklogTask" or "previewBacklogWorkPlanPromotion" or
                "promoteBacklogWorkPlan")
                responses["404"] = JsonResponse(
                    new { oneOf = new[] { Ref("BacklogIssues"), Ref("Problem") } },
                    "The project or task does not exist or is not visible to the caller.");
            if (route.OperationId == "claimBacklogTask")
                responses["503"] = ProblemResponse(
                    "A prerequisite or run owner is unavailable. Events session registration may fail after the durable claim commits; retry with the same idempotency key.");
            if (route.OperationId is "setProjectBacklogTaskPosition" or "setAllProjectBacklogTasksReady")
                responses["503"] = ProblemResponse(
                    "Queue ordering is unavailable until its reviewed schema migration is applied.");
        }
        else if (route.IsRunEventStream)
        {
            responses["400"] = ProblemResponse("The event cursor is invalid or ambiguous.");
        }
        else if (route.OperationId.Contains("Casting", StringComparison.Ordinal) &&
            route.OperationId is not ("listProjectCastingTemplates" or "listProjectCastingRoles"))
        {
            responses["400"] = ProblemResponse("The owner rejected an invalid casting request.");
            responses["404"] = ProblemResponse("The owner did not find an accessible project or proposal.");
            responses["409"] = ProblemResponse("The configuration revision, draft revision, or proposal state conflicts.");
            // Casting writes require the owner's current WriteProjects authority.
            if (route.HasJsonBody)
                responses["403"] = ProblemResponse("The owner denied current WriteProjects authority.");
            if (route.OperationId == "importProjectCasting")
            {
                responses["413"] = ProblemResponse("The casting import request exceeds 1 MiB.");
                responses["422"] = ProblemResponse("The transfer version or imported team is incompatible.");
            }
            if (route.OperationId is "formulateCastingProposal" or "analyzeCastingProposal")
            {
                responses["502"] = ProblemResponse("The accepted run returned invalid generation output or an owner contract failed.");
                responses["503"] = ProblemResponse("An owner is unavailable or the accepted run cannot execute generation.");
            }
        }
        else if (route.OperationId == "listProjectSkillInventory")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected an unknown or repeated query key, invalid cursor, or page size outside 1 through 50.");
            responses["404"] = ProblemResponse(
                "The owner hides foreign projects and memberships found inactive or stale during the inventory recheck. " +
                "Inactive membership rejected during initial caller resolution returns 403.");
        }
        else if (route.OperationId == "getProjectConfigurationChoices")
        {
            responses["400"] = ProblemResponse("The request must not include query parameters.");
            responses["404"] = ProblemResponse("The owner did not find an accessible project.");
        }
        else if (route.OperationId == "getProjectAgentHistory")
        {
            // Distinguish an unavailable owner from an agent hidden by current project configuration.
            responses["400"] = ProblemResponse("The request must not include query parameters.");
            responses["404"] = ProblemResponse("The project or configured agent is not visible to the caller.");
            responses["503"] = ProblemResponse("The Knowledge owner is unavailable.");
        }
        else if (route.OperationId == "getHostedModelReasoningCatalog")
        {
            responses["503"] = ProblemResponse("AgentHost is not configured or is unavailable.");
        }
        else if (route.OperationId is "readProjectTeamSync" or "commitProjectTeamSync")
        {
            responses["400"] = ProblemResponse(
                route.OperationId == "readProjectTeamSync"
                    ? "The request contains a query, body, or invalid repository selection code."
                    : "The preview hash, configuration revision, commit message, or current change set is invalid.");
            responses["403"] = ProblemResponse("The caller lacks current project Owner authority.");
            responses["409"] = ProblemResponse(
                "The project configuration, repository selection, repository head, or preview changed.");
            responses["429"] = ProblemResponse("The GitHub repository API rate limit was reached.");
            responses["503"] = ProblemResponse("The repository or Identity owner is unavailable.");
        }
        else if (route.OperationId == "exportProjectAgentSuite")
        {
            responses["400"] = ProblemResponse("The revision query is invalid.");
            responses["403"] = ProblemResponse("The owner denied current WriteProjects authority.");
            responses["404"] = ProblemResponse("The owner did not find an accessible project or configuration revision.");
            responses["413"] = ProblemResponse("The generated archive exceeds its response limit.");
            responses["422"] = ProblemResponse("The current team cannot be represented as an AgentSuite package.");
            responses["500"] = ProblemResponse("The owner reported an integrity error while reading retained package content.");
            responses["503"] = ProblemResponse("The AgentSuite object store is not configured.");
        }
        else if (route.OperationId == "importProjectAgentSuite")
        {
            responses["400"] = ProblemResponse("The format, archive encoding, tool connection, or blueprint data is invalid.");
            responses["403"] = ProblemResponse("The owner denied current WriteProjects authority.");
            responses["404"] = ProblemResponse("The owner did not find an accessible project.");
            responses["409"] = ProblemResponse("The configuration revision is stale, or an effective agent ID or source identity conflicts.");
            responses["413"] = ProblemResponse("The request or decoded archive exceeds its limit.");
            responses["422"] = ProblemResponse("The archive failed AgentSuite validation or is incompatible with the project configuration.");
            responses["503"] = ProblemResponse("The AgentSuite object store is not configured.");
        }
        else if (route.OperationId == "getProjectAgentSuiteImport")
        {
            responses["400"] = ProblemResponse("The source identity is not sha256: followed by 64 lowercase hex characters.");
            responses["404"] = ProblemResponse("The owner did not find the project or import record.");
            responses["500"] = ProblemResponse("The owner reported an import record integrity error.");
            responses["503"] = ProblemResponse("The AgentSuite object store is not configured.");
        }
        else if (route.OperationId == "getProjectAgentSuiteAgentPolicy")
        {
            responses["400"] = ProblemResponse("The effective agent ID does not start with 'agentsuite:'.");
            responses["404"] = ProblemResponse("The owner did not find the project or imported agent.");
            responses["500"] = ProblemResponse("The owner reported an import record integrity error.");
            responses["503"] = ProblemResponse("The AgentSuite object store is not configured.");
        }
        else if (route.OperationId is
            "generateProjectWorkflow" or
            "readProjectWorkflowGenerationJob" or
            "readProjectWorkflowGenerationResult" or
            "generateProjectWorkPlan" or
            "readProjectWorkPlanGenerationJob" or
            "readProjectWorkPlanGenerationResult")
        {
            responses["400"] = ProblemResponse("The request body, query, or idempotency key is invalid.");
            responses["404"] = ProblemResponse("The project, accepted run, or job is not visible to the caller.");
            responses["409"] = ProblemResponse(
                "The job conflicts with current state or workflow generation has not completed.");
            responses["503"] = ProblemResponse(
                "The owner, accepted run, runtime, or completed result is unavailable.");
            if (route.OperationId == "generateProjectWorkflow")
                responses["413"] = ProblemResponse("The request body exceeds 64 KiB.");
            if (route.OperationId == "generateProjectWorkPlan")
                responses["413"] = ProblemResponse("The request body exceeds 16 KiB.");
        }
        else if (route.OperationId is "readProjectMetrics" or "readProjectUsage")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected an unknown or repeated query key, an invalid ISO date or offset timestamp, " +
                "a reversed interval, a range longer than 92 days, or a bucket other than day.");
        }
        else if (route.OperationId == "listProjectRuns")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected an unknown or repeated query key, unknown state or startedBy value, " +
                "invalid cursor, or page size outside 1 through 100.");
        }
        else if (route.OperationId == "sendProjectRunMessage")
        {
            responses["400"] = ProblemResponse("The run message, query, or Idempotency-Key is invalid.");
            responses["404"] = ProblemResponse("The run or requested recipient is unavailable.");
            responses["409"] = ProblemResponse(
                "The idempotency key conflicts, is reserved for first input, or the run selection changed.");
            responses["413"] = ProblemResponse("The request exceeds 256 KiB.");
            responses["503"] = ProblemResponse("The coordinator or addressed-message journal is unavailable.");
        }
        // Both stored lists share the owner's query, authority, and Projects failure responses.
        else if (route.OperationId is "listProjectIssues" or "listProjectPullRequests")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected an unknown or repeated query key, unknown state, invalid cursor, " +
                "or page size outside 1 through 100.");
            responses["403"] = ProblemResponse(
                "The token lacks api.read or names another project, or the caller lacks current Projects " +
                "read authority. The response contains no items.");
            responses["502"] = ProblemResponse("The Projects owner returned an invalid or failed authority response.");
            // The pull request list depends on migration 032. Document its rollout-time 503 so
            // clients don't treat "not available" as an empty list.
            if (route.OperationId == "listProjectPullRequests")
                responses["503"] = ProblemResponse(
                    "pull_request_records_unavailable: Orchestrator migration 032 isn't applied, so no pull " +
                    "request records exist yet. This isn't an empty list.");
        }
        else if (route.OperationId is "previewMarketplaceSkill" or "importMarketplaceSkill")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected the request or found invalid selected skill content.");
            responses["404"] = ProblemResponse("The owner did not find the project or marketplace source.");
            responses["409"] = ProblemResponse(
                route.OperationId == "importMarketplaceSkill"
                    ? "The source or skill revision, content digest, or import idempotency key conflicts."
                    : "The marketplace source revision changed.");
            responses["422"] = ProblemResponse("The selected marketplace source exceeds the owner's size limits.");
            responses["503"] = ProblemResponse("The marketplace source or skill content store is unavailable.");
            if (route.OperationId == "importMarketplaceSkill")
                responses["500"] = ProblemResponse("The owner reported a skill content store integrity error.");
}
else if (route.OperationId is
    "captureSourceControlWorkspaceOutput" or
            "listSourceControlOutputCaptures" or
            "readSourceControlOutputCapture" or
            "readSourceControlOutputCaptureDiff" or
            "readSourceControlOutputCaptureFile")
        {
            responses["400"] = ProblemResponse("The owner rejected the request, cursor, or file path.");
            responses["404"] = ProblemResponse(
                "The owner did not find the capture or file, or withholds captures while the run is failed or indeterminate.");
            responses["409"] = ProblemResponse("The accepted run selection or owner authority changed during the request.");
            responses["503"] = ProblemResponse("The capture store is unavailable or failed an integrity check.");
        }
        else if (route.OperationId is "readPlatformByokProviderCredential" or "readProjectByokProviderCredential")
        {
            responses["400"] = ProblemResponse("The request included query parameters, a body, or invalid identifiers.");
            responses["403"] = ProblemResponse("The caller lacks current authority or the token does not match the target scope.");
            responses["404"] = ProblemResponse("No matching BYOK provider exists for this caller and target.");
        }
        else if (route.OperationId is "readPlatformByokProviderCredentialOperation" or "readProjectByokProviderCredentialOperation")
        {
            responses["400"] = ProblemResponse("The request included query parameters, a body, or invalid identifiers.");
            responses["403"] = ProblemResponse("The caller lacks current authority or the token does not match the target scope.");
            responses["404"] = ProblemResponse("No matching credential operation exists for this caller and target.");
            responses["409"] = ProblemResponse("The operation ID belongs to a different scope, provider, or actor.");
            responses["503"] = ProblemResponse("Identity Broker or Projects & Config is unavailable.");
        }
        else if (route.OperationId == "listProjectRoleAssignments")
        {
            responses["400"] = ProblemResponse("The request included query parameters.");
            responses["403"] = ProblemResponse(
                "The caller is not a tenant admin or a project Owner, or the token lacks api.read or is resource-bound.");
            responses["404"] = ProblemResponse("The owner did not find the project in the caller's tenant.");
        }
        else if (route.OperationId == "readProjectSetupAuthorityAudit")
        {
            responses["400"] = ProblemResponse("The request included an invalid invocation ID or query parameters.");
            responses["403"] = ProblemResponse(
                "The caller is not a current tenant admin or Owner of every linked project, or the token lacks api.read or is resource-bound.");
        }
        else if (route.OperationId is "createP1InvocationSetup" or "readP1InvocationSetup")
        {
            responses["400"] = ProblemResponse("The invocation ID or setup-only request is invalid.");
            responses["403"] = ProblemResponse(
                "The unbound caller lacks the required scopes or current TenantAdmin authority, the selected tenant does not match, or the setup receipt is no longer current.");
            responses["409"] = ProblemResponse("The invocation conflicts with its receipt or its current readback is stale.");
            responses["503"] = ProblemResponse("The Projects owner is unavailable.");
        }
        else if (route.OperationId is "assignProjectRole" or "revokeProjectRoleAssignment")
        {
            responses["400"] = ProblemResponse(
                "The owner rejected the role, principal ID, or expected revision.");
            responses["403"] = ProblemResponse(
                "The caller is not a current tenant admin with api.read and projects.admin.");
            responses["404"] = ProblemResponse(
                "The owner did not find the project, the assignment, or an active tenant member with the principal ID.");
            responses["409"] = ProblemResponse(
                route.OperationId == "assignProjectRole"
                    ? "The project is archived or the principal already has this active role."
                    : "The assignment revision changed, or it is the last Owner of an active project.");
            responses["503"] = ProblemResponse(
                "Project role assignment is not enabled because the runtime database grants are not applied.");
        }
        else if (route.OperationId is "readPlatformNativeAcsPolicy" or "listPlatformNativeAcsPolicyRevisions" or
            "readPlatformNativeAcsPolicyRevision" or "listPlatformGovernanceDecisions" or
            "validatePlatformNativeAcsPolicy" or "preflightPlatformNativeAcsPolicy" or
            "writePlatformNativeAcsPolicy" or "validateProjectNativeAcsPolicy" or
            "writeProjectNativeAcsPolicy" or
            "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval" or
            "listProjectNativeAcsPolicies" or
            "readProjectNativeAcsPolicy" or
            "listProjectNativeAcsPolicyRevisions" or "readProjectNativeAcsPolicyRevision" or
            "listProjectGovernanceDecisions")
        {
            responses["400"] = ProblemResponse(route.OperationId == "readPlatformNativeAcsPolicy"
                ? "The request includes a query, body, content type, or transfer encoding."
                : "The request includes an undeclared query value or invalid policy selector.");
            var isProjectPolicyRead = route.OperationId is
                "listProjectNativeAcsPolicies" or "readProjectNativeAcsPolicy" or
                "listProjectNativeAcsPolicyRevisions" or "readProjectNativeAcsPolicyRevision" or
                "listProjectGovernanceDecisions";
            responses["403"] = ProblemResponse(route.OperationId is "validateProjectNativeAcsPolicy" or
                "writeProjectNativeAcsPolicy" or
                "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval"
                ? "The caller lacks current Project Policy author authority."
                : isProjectPolicyRead
                    ? "The caller lacks current Project Policy read authority."
                    : "The caller lacks current Platform administrator authority.");
            if (route.OperationId is "readPlatformNativeAcsPolicy" or "readPlatformNativeAcsPolicyRevision" or
                "preflightPlatformNativeAcsPolicy" or
                "readProjectNativeAcsPolicy" or "readProjectNativeAcsPolicyRevision" or "validateProjectNativeAcsPolicy" or
                "writeProjectNativeAcsPolicy" or
                "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval" or
                "listProjectGovernanceDecisions")
                responses["404"] = ProblemResponse(route.OperationId is "validateProjectNativeAcsPolicy" or
                    "writeProjectNativeAcsPolicy" or
                    "createProjectNativeAcsPolicyBaselineApproval" or "revokeProjectNativeAcsPolicyBaselineApproval" or
                    "listProjectGovernanceDecisions"
                    ? "The Project does not exist in the selected tenant or is not visible to the caller."
                    : "No current or requested Policy revision exists.");
            if (route.OperationId is "readPlatformNativeAcsPolicy" or "listPlatformNativeAcsPolicyRevisions" or
                "readPlatformNativeAcsPolicyRevision" or "listPlatformGovernanceDecisions" or
                "preflightPlatformNativeAcsPolicy" or
                "listProjectNativeAcsPolicies" or
                "readProjectNativeAcsPolicy" or "listProjectNativeAcsPolicyRevisions" or
                "readProjectNativeAcsPolicyRevision" or "listProjectGovernanceDecisions")
            {
                responses["500"] = ProblemResponse(route.OperationId is "listPlatformGovernanceDecisions" or
                    "listProjectGovernanceDecisions"
                    ? "A stored governance decision record failed its integrity check."
                    : "The stored Policy source failed its integrity check.");
                responses["503"] = ProblemResponse(route.OperationId is "listPlatformGovernanceDecisions" or
                    "listProjectGovernanceDecisions"
                    ? "The governance decision source is unavailable."
                    : "The Policy source is unavailable.");
            }
            if (route.HasJsonBody)
            {
                responses["413"] = ProblemResponse(
                    $"The request body exceeds the {route.MaximumRequestBodyBytes}-byte route limit.");
                responses["415"] = ProblemResponse("The request Content-Type must be application/json.");
                if (route.OperationId is not ("revokeProjectNativeAcsPolicyBaselineApproval" or "preflightPlatformNativeAcsPolicy"))
                    responses["422"] = ProblemResponse("The native ACS policy artifact is invalid.");
                if (route.OperationId != "preflightPlatformNativeAcsPolicy")
                    responses["429"] = ProblemResponse("The caller reached the policy validation limit.");
                responses["503"] = ProblemResponse(
                    route.OperationId is "writePlatformNativeAcsPolicy" or "writeProjectNativeAcsPolicy"
                        ? "Policy head changes are disabled, validation is busy, or a validation dependency is unavailable."
                        : route.OperationId == "preflightPlatformNativeAcsPolicy"
                            ? "The Policy source is unavailable."
                            : "Validation is busy or a validation dependency is unavailable.");
            }
            if (route.OperationId is "writePlatformNativeAcsPolicy" or
                "preflightPlatformNativeAcsPolicy" or
                "writeProjectNativeAcsPolicy" or
                "createProjectNativeAcsPolicyBaselineApproval" or
                "revokeProjectNativeAcsPolicyBaselineApproval")
                responses["409"] = ProblemResponse(
                    route.OperationId == "preflightPlatformNativeAcsPolicy"
                        ? "The Platform Policy head, approved commit decision, or model host ceiling does not match."
                        : "The expected revision is stale, a concurrent write conflicted, or the idempotency key conflicts.");
        }
        else if (route.OperationId is "readAcceptedRunSkillRefreshInputs" or "refreshAcceptedRunSkill")
        {
            responses["400"] = ProblemResponse("The request has an unsupported query string or invalid refresh body.");
            responses["403"] = ProblemResponse("The caller lacks verified human Project write authority.");
            responses["404"] = ProblemResponse("The Project, run, agent, or assigned Skill revision does not exist.");
            responses["409"] = ProblemResponse("A concurrent change, revocation, stale Policy pin, or idempotency conflict occurred.");
            if (route.HasJsonBody)
            {
                responses["413"] = ProblemResponse(
                    $"The request body exceeds the {route.MaximumRequestBodyBytes}-byte route limit.");
                responses["422"] = ProblemResponse("The Skill revision is not eligible for refresh or failed current policy.");
            }
            responses["503"] = ProblemResponse("Skill admission is inactive or a required dependency is unavailable.");
        }
        else if (IsModelProviderDraftRoute(route.OperationId))
        {
            responses["400"] = DraftErrorResponse(
                "The request has an invalid body, URL, provider ID, or list query.");
            responses["403"] = DraftErrorResponse(
                "The caller lacks api.read, projects.admin, current membership, or the required current role and binding.");
            if (route.OperationId is "readPlatformByokProviderDraft" or "activatePlatformByokProviderDraft" or
                "readProjectByokProviderDraft" or
                "listProjectByokProviderDrafts" or "createProjectByokProviderDraft" or
                "updateProjectByokProviderDraft")
                responses["404"] = DraftErrorResponse("No Draft exists in the requested scope.");
            responses["409"] = DraftErrorResponse(
                "The save conflicts or an existing Draft URL needs a safe revisioned update.");
            if (route.OperationId == "activatePlatformByokProviderDraft")
                responses["422"] = DraftErrorResponse(
                    "The selected provider lacks current credential or rate-card evidence.");
            if (route.HasJsonBody)
            {
                responses["413"] = DraftErrorResponse(
                    route.OperationId is "activatePlatformByokProviderDraft" or "deactivatePlatformByokProviderDraft"
                        ? "The switch body exceeds the 8192-byte limit."
                        : "The save body exceeds the 32768-byte limit.");
                responses["415"] = DraftErrorResponse("The save request must use a JSON content type.");
            }
            responses["503"] = DraftErrorResponse("Projects & Config could not complete the Draft request.");
        }

        if (route.Owner == GatewayOwner.Environment)
        {
            var errorStatuses = route.OperationId switch
            {
                "listRunEnvironments" or "listPlatformEgressDestinations" => new[] { "400", "403", "503" },
                "readEnvironmentLifecycle" =>
                    new[] { "403", "404", "503" },
                "readEnvironmentWorkspaceVolume" =>
                    new[] { "403", "404", "409", "503" },
                "listEnvironmentWorkspaceVolumes" =>
                    new[] { "400", "403", "404", "409", "503" },
                "readEnvironmentSandboxProviderAttempts" =>
                    new[] { "400", "403", "404", "409", "503" },
                "readEnvironmentSandboxLateResourceCleanups" =>
                    new[] { "403", "404", "409", "503" },
                "bindEnvironmentWorkspaceVolume" or "unbindEnvironmentWorkspaceVolume" or
                "releaseEnvironmentWorkspaceVolume" or "provisionEnvironmentSandbox" or
                "readEnvironmentSandbox" or "abandonEnvironmentSandbox" or
                "reconcileEnvironmentSandbox" =>
                    new[] { "400", "403", "404", "409", "422", "503" },
                _ => new[] { "403", "404", "503" },
            };
            foreach (var status in errorStatuses)
            {
                var errorDescription = status switch
                {
                    "400" => "The request or pagination input is invalid.",
                    "403" => "Current project authority or the separate run-selection permission is missing.",
                    "404" => "The authorized owner could not find the requested Environment, volume, or operation.",
                    "409" => "The owner rejected a stale generation, fence, or lifecycle transition.",
                    "422" => "The owner rejected an unsupported or invalid provider operation.",
                    _ => "The Environment owner is unavailable or not configured.",
                };
                var responseSchema = status == "409" &&
                    route.OperationId is "bindEnvironmentWorkspaceVolume" or
                        "unbindEnvironmentWorkspaceVolume" or "releaseEnvironmentWorkspaceVolume"
                    ? new
                    {
                        oneOf = new[]
                        {
                            Ref("EnvironmentWorkspaceVolumeMutationStatus"),
                            Ref("EnvironmentApiErrorOrProblem"),
                        },
                    }
                    : Ref("EnvironmentApiErrorOrProblem");
                responses[status] = JsonResponse(responseSchema, errorDescription);
            }
            responses["403"] = JsonResponse(
                Ref("EnvironmentApiErrorOrProblem"),
                "The Gateway or Environment owner denied the request.");
            if (route.MaximumRequestBodyBytes is { } maximumRequestBodyBytes)
                responses["413"] = ProblemResponse(
                    $"The request body exceeds the {maximumRequestBodyBytes}-byte route limit.");
        }

        var description =
            $"Owner: {route.Owner}. The Gateway forwards the validated bearer and does not infer identity " +
            "from request bodies or caller-controlled identity headers. Owner authorization and JSON " +
            "contracts remain authoritative.";
        if (route.OperationId == "getAuthorizationTargetContext")
        {
            description +=
                " Requires api.read and an unbound current PlatformAdmin. Returns the Projects database namespace " +
                "and fresh effective authority. Rejects a query or body and returns static errors.";
        }
        else if (route.OperationId is "listRunEnvironments" or "listEnvironmentWorkspaceVolumes")
        {
            description +=
                " Discovery requires current Projects WriteProjects authority and the " +
                "separate ReadRunSelection permission for the target project. The owner rechecks authority " +
                "for each page. An authorized empty page does not mean access was skipped; the opaque cursor " +
                (route.OperationId == "listRunEnvironments"
                    ? "is bound to the tenant, project, and run."
                    : "is bound to the tenant, project, run, Environment, and current lifecycle generation.");
        }
        else if (route.OperationId is "readEnvironmentLifecycle" or "readEnvironmentWorkspaceVolume")
        {
            description +=
                " This metadata read requires current Projects ReadProjects authority for the target project " +
                "and matching tenant. Any project or run binding in the bearer must match the route. " +
                "An authorized unknown resource returns 404.";
        }
        else if (route.Owner == GatewayOwner.Environment)
        {
            description +=
                " This control operation requires current Projects WriteProjects authority and the separate " +
                "ReadRunSelection permission, plus the owner's exact resource, generation, and provider-fence " +
                "checks. The owner rechecks authority around protected work. A 202 response is pending, not " +
                "completion. Responses are not cacheable.";
        }
        if (route.OperationId is "listProjectRoleAssignments")
        {
            description +=
                " Returns only active assignments. A current tenant admin or a project Owner can read the list.";
        }
        else if (route.OperationId == "readProjectSetupAuthorityAudit")
        {
            description +=
                " Requires an unbound api.read token and current TenantAdmin authority, or current Owner authority " +
                "for every linked project in the selected tenant. The result contains no tokens or secret fields. " +
                "Responses are no-store. When the bounded result exceeds 32 records, complete is false and truncated is true.";
        }
        else if (route.OperationId == "createP1InvocationSetup")
        {
            description +=
                " Requires the existing unbound api.read and projects.admin bearer, " +
                "the selected tenant and current TenantAdmin authority. The Projects owner calls its " +
                "SECURITY DEFINER issue function, which atomically creates the project, initial configuration, " +
                "Owner and Orchestrator assignments, audit events and immutable setup receipt; the runtime " +
                "principal receives only EXECUTE on the issue/read functions, not direct setup-ledger access. " +
                "Exact replays recheck current authority. No body, existing project ID or resource ID is accepted. " +
                "Returns only the genuine setup receipt with no-store. This is not run, Environment, Sandbox or " +
                "runtime creation authorization.";
        }
        else if (route.OperationId == "readP1InvocationSetup")
        {
            description +=
                " Requires the existing unbound api.read and projects.admin bearer, " +
                "the selected tenant and current TenantAdmin authority. Calls only the existing read function, " +
                "rechecking current authority and exact setup readback. An unknown, foreign or revoked locator " +
                "is denied without issuing a project, assignments, audits or setup rows. Accepts no body or query. " +
                "Returns only the immutable Projects setup receipt with no-store, not resource creation authority " +
                "or a guarantee that authority remains unchanged after the read.";
        }
        else if (route.OperationId == "sendProjectRunMessage")
        {
            description +=
                " Requires api.read, projects.orchestrator, and an exact run-bound owner token for this project " +
                "and run, plus fresh accepted Projects run-selection authority. The authenticated issuer and " +
                "subject are the sender; caller-supplied sender identities are not accepted. The optional " +
                "targetSessionId defaults to the run coordinator. A required Idempotency-Key makes retries " +
                "return the same Events journal admission receipt; reusing the key with different text returns 409.";
        }
        if (route.OperationId is "assignProjectRole" or "revokeProjectRoleAssignment")
        {
            description +=
                " Only a current tenant admin can change project roles. The owner rechecks the caller's exact " +
                "TenantAdmin assignment in the same serializable transaction as the change and writes an " +
                "authority audit event. Revocation requires the assignment's current revision.";
        }
        if (route.OperationId == "listProjectSkillInventory")
        {
            description +=
                " This metadata-only read requires api.read, projects.admin, active membership in the current " +
                "tenant, and current TenantAdmin or project Owner authority. The owner rechecks authority " +
                "after the read and permits archived projects. The opaque cursor uses stable SkillId-ascending " +
                "order in C collation, then revision-descending order. It does not make multiple pages a " +
                "snapshot. Query rejection and authorization statuses remain owner-defined and pass through unchanged.";
        }
        else if (route.OperationId == "listPlatformGovernanceDecisions")
        {
            description +=
                " Requires api.read, active membership, an unbound request, and current PlatformAdmin authority. " +
                "Returns newest-first redacted governance decision records for one Platform resource stream, " +
                "optionally filtered by requestId and preparationId. " +
                "pageSize defaults to 20 and ranges from 1 to 100; beforeSequence is a positive Int64 sequence " +
                "cursor. Page reads validate integrity only within the returned page; they do not verify the full " +
                "cross-page chain or a retained checkpoint. The response is no-store.";
        }
        else if (route.OperationId == "listProjectGovernanceDecisions")
        {
            description +=
                " Requires api.read, active membership, an unbound token or a token bound to this Project, and " +
                "current TenantAdmin or project Owner, Contributor, or Viewer authority. Returns newest-first " +
                "redacted governance decision records for one Project resource stream. pageSize defaults to 20 " +
                "and ranges from 1 to 100; beforeSequence is a positive Int64 sequence cursor. Page reads validate " +
                "integrity only within the returned page; they do not verify the full cross-page chain or a " +
                "retained checkpoint. The response is no-store.";
        }
        else if (route.OperationId == "listPlatformNativeAcsPolicyRevisions")
        {
            description +=
                " Requires api.read, active membership, an unbound request, and current PlatformAdmin authority; " +
                "projects.admin is not required. Returns newest-first metadata for the stable Platform Policy " +
                "lineage. pageSize defaults to 20 and ranges from 1 to 100. The opaque cursor binds the page size, " +
                "Policy ID, and starting revision. Each page rechecks current authority. The response is no-store; " +
                "history hashes do not verify artifact bytes.";
        }
        else if (route.OperationId == "listProjectNativeAcsPolicies")
        {
            description +=
                " Requires api.read, active membership in the selected tenant, an unbound request, and current " +
                "TenantAdmin or project Owner, Contributor, or Viewer authority. Returns metadata for Project " +
                "Policy heads visible to the caller, ordered by Project ID. pageSize defaults to 20 and ranges " +
                "from 1 to 100. The opaque cursor selects the next Project ID; each page rechecks access and reads " +
                "current heads, so pages do not form a snapshot. The response is no-store.";
        }
        else if (route.OperationId == "readProjectNativeAcsPolicy")
        {
            description +=
                " Requires api.read, active membership, and current TenantAdmin or project Owner, Contributor, " +
                "or Viewer authority. The caller must use an unbound token or a token bound to this Project. " +
                "Returns the complete current artifact only after checking its content hash. The response is no-store.";
        }
        else if (route.OperationId == "validateProjectNativeAcsPolicy")
        {
            description +=
                " Requires an unbound identity with api.read, projects.admin, current membership, and " +
                "current Owner or TenantAdmin authority for the Project. Validates the exact submitted " +
                "native artifact without reading or changing Policy state. Project artifacts omit Platform " +
                "network data. Validation does not approve or activate the artifact.";
        }
        else if (route.OperationId == "writeProjectNativeAcsPolicy")
        {
            description +=
                " Requires an unbound identity with api.read, projects.admin, current membership, and " +
                "current Owner or TenantAdmin authority for the Project. Creates Skills-only revision 1 " +
                "when no Project Policy head exists by consuming a pinned Project Policy baseline. " +
                "expectedRevision must be null for a new write. Non-Skills files and manifest must match " +
                "the pinned baseline. The response is no-store.";
        }
        else if (route.OperationId == "listProjectNativeAcsPolicyRevisions")
        {
            description +=
                " Requires api.read, active membership, and current TenantAdmin or project Owner, Contributor, " +
                "or Viewer authority. The caller must use an unbound token or a token bound to this Project. " +
                "Returns newest-first metadata for the stable Project Policy lineage. pageSize defaults to 20 " +
                "and ranges from 1 to 100. The opaque cursor binds the Project, Policy ID, page size, and starting " +
                "revision. Each page rechecks current authority. The response is no-store.";
        }
        else if (route.OperationId == "readProjectNativeAcsPolicyRevision")
        {
            description +=
                " Requires api.read, active membership, and current TenantAdmin or project Owner, Contributor, " +
                "or Viewer authority. The caller must use an unbound token or a token bound to this Project. " +
                "revision is a canonical positive decimal Int64. The owner returns the complete retained artifact " +
                "only after checking its content hash. The response is no-store.";
        }
        else if (route.OperationId == "readPlatformNativeAcsPolicyRevision")
        {
            description +=
                " Requires api.read, active membership, an unbound request, and current PlatformAdmin authority; " +
                "projects.admin is not required. revision is a canonical positive decimal Int64. The owner returns " +
                "the complete retained artifact only after checking its content hash, with the original creation " +
                "time. The response is no-store. This source read does not validate or activate the policy.";
        }
        else if (route.OperationId is "readProjectMetrics" or "readProjectUsage")
        {
            description +=
                " Requires api.read, the owner and Projects audiences, and fresh Projects readProjects or " +
                "readRunSelection project authority, or tenant readProjects. A run-bound caller sees only its run. " +
                "Responses are no-store. The half-open UTC interval [from,to) defaults to the preceding 30 days " +
                "and cannot exceed 92 days. Cross-project overview is out of scope. Usage reads never price or budget.";
        }
        else if (route.OperationId == "searchProjectAzureRetailPrices")
        {
            description +=
                " Requires api.read and either current PlatformAdmin authority or current Owner authority on the " +
                "project in the path. Events asks Projects to check current authority on every request before " +
                "searching Azure Retail. Project-bound tokens must match the path; run-bound callers are denied. " +
                "region contains 1 to 64 ASCII letters or digits; search contains 1 to 64 " +
                "ASCII letters, digits, periods, hyphens, or spaces. A null usdPer1M means the meter does not use " +
                "a supported per-token unit or base tier. Responses are no-store.";
        }
        else if (route.OperationId == "savePlatformManualRuntimeRateCard")
        {
            description +=
                " Requires api.read, projects.admin, active membership, an unbound request, and current " +
                "PlatformAdmin authority checked through Projects before reading the 64 KiB UTF-8 JSON body. " +
                "Rejects encoded path aliases and query parameters. Decimal rates are forwarded without " +
                "JavaScript number conversion and parsed as exact decimals by the owner. Returns 201 for a " +
                "new version, 200 for identical canonical content, and 409 for conflicting content or a " +
                "legacy row; choose a new version instead of overwriting the conflicting card. Responses " +
                "include a strong SHA-256 ETag and Cache-Control: no-store.";
        }
        else if (route.OperationId == "savePlatformAzureRetailRuntimeRateCard")
        {
            description +=
                " Requires api.read, projects.admin, active membership, an unbound request, and current " +
                "PlatformAdmin authority checked through Projects before reading the 64 KiB UTF-8 JSON body " +
                "and again after Azure Retail verification. Rejects encoded path aliases and query parameters. " +
                "Verifies one eligible tier-zero USD Consumption 1K/1M meter per selected slot, returns 201 " +
                "for a new version, 200 for an exact replay without calling Azure, 409 for changed prices or " +
                "conflicting content, and 503 when Azure Retail or storage is unavailable, with a strong " +
                "SHA-256 ETag and Cache-Control: no-store.";
        }
        else if (route.OperationId == "listProjectRuns")
        {
            description +=
                " This read requires api.read and fresh Projects readProjects or readRunSelection authority on " +
                "the project, or tenant readProjects authority. A run-bound token sees only its own run. Runs are " +
                "ordered by createdAt descending, then runId descending. The opaque cursor is valid only with " +
                "the same project, state filter, startedBy filter, and page size; when startedBy=me, it is also " +
                "bound to the exact caller identity. Multiple pages are not a snapshot. startedBy=me matches both " +
                "the configured issuer and subject.";
        }
        else if (route.OperationId == "listProjectIssues")
        {
            description +=
                " This read returns issues that periodic issue sync stored in the project backlog. It makes no " +
                "source control provider call. It requires api.read and fresh Projects readProjects authority " +
                "on the project or tenant, the same authority as the project backlog read, and rejects " +
                "run-bound tokens. Archived tasks are not returned. The state filter is open, closed, or all, " +
                "and the default is open. Issues are ordered by number descending, then taskId descending. " +
                "The stored issue has no URL or author. The opaque cursor is valid only with the same project, " +
                "state filter, and page size, and multiple pages are not a snapshot.";
        }
        else if (route.OperationId == "listProjectPullRequests")
        {
            description +=
                " This read returns pull requests that project runs created or reused through Source Control, " +
                "as recorded at that time. It makes no source control provider call. It isn't a complete " +
                "pull request history: recording starts when Orchestrator migration 032 is applied, and " +
                "coverage.recordedSince states that time. Older pull requests, and pull requests that no run " +
                "created or reused, aren't listed. Before migration 032 is applied, the read returns 503 " +
                "pull_request_records_unavailable instead of an empty list. It requires api.read and fresh " +
                "Projects readProjects or readRunSelection authority on the project, or tenant readProjects " +
                "authority. A run-bound token sees only its run's pull requests. The state filter is open, " +
                "closed, merged, or all, and the default is open. State is the recorded state, not the live " +
                "provider state. Each item keeps its runId, disposition (created or reused), and recordedAt. " +
                "Items are ordered by recordedAt descending, then runId, pinId, and number descending. The " +
                "opaque cursor is valid only with the same project, state filter, and page size, and multiple " +
                "pages are not a snapshot.";
        }
        else if (route.OperationId is
            "generateProjectWorkflow" or
            "readProjectWorkflowGenerationJob" or
            "readProjectWorkflowGenerationResult" or
            "generateProjectWorkPlan" or
            "readProjectWorkPlanGenerationJob" or
            "readProjectWorkPlanGenerationResult")
        {
            description += route.OperationId is "generateProjectWorkflow" or "generateProjectWorkPlan"
                ? " This accepted operation creates or reattaches one durable workflow-generation job. The run-bound " +
                  "Authorization bearer supplies run authority. The separate, unbound " +
                  "X-Agentweaver-Project-Authorization bearer supplies current writeProjects authority for this exact " +
                  "project. Both bearers must identify the same actor and tenant. The public Location, statusUrl, and " +
                  "resultUrl identify this project and job. An accepted response does not mean generation is complete."
                : " This read uses the run-bound Authorization bearer and current owner checks. The project-writer " +
                  "header is not required. Job reads remain bound to the stored job's project, run, actor, tenant, " +
                  "and accepted selection.";
        }
        else if (route.OperationId.Contains("Casting", StringComparison.Ordinal))
        {
            description += route.OperationId switch
            {
                "formulateCastingProposal" or "analyzeCastingProposal" =>
                    " This operation uses the Authorization bearer only for the exact accepted run in Orchestrator and " +
                    "the X-Agentweaver-Project-Authorization bearer only for the current Projects & Config write. " +
                    "Both must belong to the same caller. It stages a pending, revision-bound proposal; it never " +
                    "updates live configuration. Only the existing proposal confirmation operation can do that.",
                "listProjectCastingTemplates" or "listProjectCastingRoles" =>
                    " Catalog reads require an authenticated Broker bearer.",
                "listProjectCastingProposals" or "getProjectCastingProposal" =>
                    " The owner requires current ReadProjects authority.",
                _ => " The owner requires current WriteProjects authority, including api.read and projects.admin. " +
                    "Revision comparisons remain in request bodies; no Idempotency-Key header is required.",
            };
        }
        else if (route.OperationId == "getProjectAgentSuiteImport")
        {
            description +=
                " This read requires current project read authority. It returns the immutable record for one native " +
                "source identity: native digests and IDs, effective agent IDs, capability blockers, and retained " +
                "blob digests.";
        }
        else if (route.OperationId == "exportProjectAgentSuite")
        {
            description +=
                " This write-authorized read exports the selected configuration revision as a content-tar-gzip " +
                "AgentSuite package. Remote tool endpoints, secret headers, and connection IDs are replaced by " +
                "portable binding slots; the archive is validated before it is returned.";
        }
        else if (route.OperationId == "importProjectAgentSuite")
        {
            description +=
                " This write requires current WriteProjects authority and the current expectedConfigurationRevision. " +
                "It validates the archive offline, retains original blobs, and stages one casting proposal. It does " +
                "not activate, build, or run agents, contact tool endpoints, or choose a model. A repeated request " +
                "returns the same proposal. 200 with a null proposal means every agent already exists unchanged.";
        }
        else if (route.OperationId == "getProjectAgentSuiteAgentPolicy")
        {
            description +=
                " This read requires current project read authority. It returns the policy bound to one imported " +
                "effective agent ID, or a null policy when none is bound. A policy is retained, not enforced.";
        }
        else if (route.OperationId is "readProjectTeamSync" or "commitProjectTeamSync")
        {
            description +=
                " Requires current project Owner authority, an active project with a GitHub App repository selection, " +
                "and a short-lived repository selection code in the " + ProjectTeamSyncContract.SelectionCodeHeader +
                " header. The preview derives `.squad/team.md` and current cast-member charter files from the " +
                "Projects configuration; it does not load repository files as a team roster. Commit requires both " +
                "the preview changeSetHash and configurationRevision and writes only the previewed `.squad/` paths. " +
                "No repository files are mirrored automatically.";
        }
        else if (route.OperationId.Contains("ChiefOfStaff", StringComparison.Ordinal))
        {
            description +=
                " This caller-private route requires api.read and an unbound token. The owner reads fresh Projects " +
                "authority on every call and returns only the caller's rows. Content in a project the caller can no " +
                "longer read is returned with access unavailable and without project fields. Priority writes require " +
                "the current revision and never change run, session, or gate state.";
        }
        else if (route.OperationId is "previewMarketplaceSkill" or "importMarketplaceSkill")
        {
            description +=
                " The owner reads selected source bytes at the supplied resolved commit and path, then rechecks " +
                "the source revision and current actor/project authority. Preview returns validation metadata " +
                "and a content digest, not the source bytes. Import also requires the expected digest and " +
                "idempotency key and returns the owner's immutable revision receipt with source provenance.";
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["operationId"] = route.OperationId,
            ["summary"] = route.Summary,
            ["description"] = description,
            ["security"] = new[] { new Dictionary<string, string[]> { ["Bearer"] = [] } },
            ["parameters"] = parameters,
            ["requestBody"] = route.HasJsonBody
                ? new
                {
                    required = route.JsonBodyRequired,
                    content = CreateRequestBodyContent(route, contract),
                }
                : null,
            ["responses"] = responses,
            ["x-agentweaver-owner"] = route.Owner.ToString(),
            ["x-agentweaver-owner-path"] = route.OwnerPath,
            ["x-agentweaver-accepted-only"] = route.AcceptsOnly,
            ["x-agentweaver-stream"] = route.IsRunEventStream ? "server-sent-events" : null,
            ["x-agentweaver-max-request-body-bytes"] = route.MaximumRequestBodyBytes,
            ["x-agentweaver-max-response-bytes"] = route.MaximumResponseBytes,
            ["x-agentweaver-mcp-excluded"] = route.ExcludeFromMcp,
        };
    }

    private static Dictionary<string, object> CreateRequestBodyContent(
        GatewayRoute route,
        OperationContract contract)
    {
        var content = new Dictionary<string, object>
        {
            ["application/json"] = new
            {
                schema = Ref(contract.RequestSchema
                    ?? throw new InvalidOperationException(
                        $"The OpenAPI request schema for '{route.OperationId}' is missing.")),
            },
        };
        if (route.OperationId is "setPlatformByokProviderCredential" or "setProjectByokProviderCredential")
        {
            content["application/octet-stream"] = new
            {
                schema = new { type = "string", format = "binary" },
            };
        }
        return content;
    }

    private static object JsonResponse(
        object schema,
        string description,
        IReadOnlyDictionary<string, object>? headers = null)
    {
        var response = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["description"] = description,
            ["content"] = new Dictionary<string, object>
            {
                ["application/json"] = new
                {
                    schema,
                },
            },
        };
        if (headers is not null)
            response["headers"] = headers;
        return response;
    }

    private static object ProblemResponse(string description) =>
        new
        {
            description,
            content = new Dictionary<string, object>
            {
                ["application/problem+json"] = new
                {
                    schema = new Dictionary<string, object> { ["$ref"] = "#/components/schemas/Problem" },
                },
            },
        };

    private static object CoordinationReadErrorResponse(string description) =>
        new
        {
            description,
            content = new Dictionary<string, object>
            {
                ["application/json"] = new { schema = Obj(["error"], ("error", Str())) },
                ["application/problem+json"] = new { schema = Ref("Problem") },
            },
        };

    private static object DraftErrorResponse(string description)
    {
        var response = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["description"] = description,
            ["content"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["application/json"] = new { schema = Ref("ModelProviderDraftError") },
                ["application/problem+json"] = new
                {
                    schema = Ref("Problem"),
                },
            },
            ["headers"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Cache-Control"] = new
                {
                    description = "Provider Draft responses are not cacheable.",
                    schema = new { type = "string", example = "no-store" },
                },
            },
        };
        return response;
    }

    private static bool IsModelProviderDraftRoute(string operationId) =>
        operationId is "readPlatformByokDeploymentBindings" or "listPlatformByokProviderDrafts" or "readPlatformByokProviderDraft" or
            "createPlatformByokProviderDraft" or "updatePlatformByokProviderDraft" or
            "removePlatformByokProvider" or
            "activatePlatformByokProviderDraft" or "deactivatePlatformByokProviderDraft" or
            "listProjectByokProviderDrafts" or "readProjectByokProviderDraft" or
            "createProjectByokProviderDraft" or "updateProjectByokProviderDraft" or
            "removeProjectByokProvider";

    private static object EventStreamResponse() =>
        new
        {
            description =
                "Ordered committed session events. Each SSE id is the journal cursor and can be supplied as " +
                "Last-Event-ID when reconnecting. Current project read authority is checked before each event.",
            content = new Dictionary<string, object>
            {
                ["text/event-stream"] = new
                {
                    schema = new { type = "string" },
                },
            },
        };

    /// <summary>Describes the raw bytes of one captured file and the digest header that verifies them.</summary>
    private static object OutputFileResponse() =>
        new
        {
            description =
                "The exact bytes of the captured file. The digest header holds the lowercase hexadecimal " +
                "SHA-256 of the body.",
            headers = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [GatewayRouteCatalog.SourceControlOutputSha256Header] = new
                {
                    description = "Lowercase hexadecimal SHA-256 digest of the response body.",
                    schema = new { type = "string" },
                },
            },
            content = new Dictionary<string, object>
            {
                ["application/octet-stream"] = new
                {
                    schema = Ref("SourceControlOutputFileContent"),
                },
            },
        };

    private static object PathParameterSchema(string constraint) => constraint switch
    {
        "guid" => new { type = "string", format = "uuid" },
        "long" => Int(),
        _ => new { type = "string" },
    };

    private static bool IsRequiredQueryParameter(string operationId, string name) =>
        operationId == "searchProjectAzureRetailPrices" && name is "region" or "search" ||
        operationId == "removeMarketplaceSource" && name == "expectedRevision" ||
        operationId == "revokeProjectRoleAssignment" && name == "expectedRevision" ||
        operationId == "removeChiefOfStaffPriorityLink" && name == "expectedRevision" ||
        operationId == "browseMarketplaceSource" && name == "expectedSourceRevision" ||
        operationId == "readSourceControlOutputCaptureFile" && name == "path" ||
        (operationId is "readWorkspaceRepositoryTree" or "readWorkspaceRepositoryFile") && name == "ref" ||
        operationId == "previewBacklogWorkPlanPromotion" && name == "rootSessionId" ||
        operationId == "readEnvironmentSandbox" && name == "networkPolicyGeneration" ||
        (operationId is "listPlatformGovernanceDecisions" or "listProjectGovernanceDecisions") &&
            name is "resourceType" or "resourceId";

    private static object QuerySchema(string operationId, string name)
    {
        if (operationId == "readRunEgress")
            return name == "limit"
                ? new { type = "integer", minimum = 1, maximum = 100, @default = 50 }
                : new { type = "string", minLength = 1, maxLength = 2048 };
        if (operationId is "listPlatformGovernanceDecisions" or "listProjectGovernanceDecisions")
            return name switch
            {
                "resourceType" => new { type = "string", minLength = 1, maxLength = 64 },
                "resourceId" => new { type = "string", minLength = 1, maxLength = 256 },
                "pageSize" => new { type = "integer", minimum = 1, maximum = 100, @default = 20 },
                "beforeSequence" => new { type = "integer", format = "int64", minimum = 1 },
                "requestId" or "preparationId" => Uuid(),
                _ => new { type = "string", minLength = 1, maxLength = 256 },
            };
        if (operationId == "readCheckpointRecoveryEvents")
            return name == "limit"
                ? new { type = "integer", minimum = 1, maximum = 200, @default = 100 }
                : new { type = "string", minLength = 1, maxLength = 2048 };
        if (operationId == "searchProjectAzureRetailPrices")
            return name == "region"
                ? new { type = "string", minLength = 1, maxLength = 64, pattern = "^[A-Za-z0-9]{1,64}$" }
                : new { type = "string", minLength = 1, maxLength = 64, pattern = "^[A-Za-z0-9 .-]{1,64}$" };
        if (operationId is "listPlatformByokProviderDrafts" or "listProjectByokProviderDrafts")
            return name switch
            {
                "pageSize" => new { type = "integer", minimum = 1, maximum = 100, @default = 50 },
                _ => new { type = "string", minLength = 1, maxLength = 128 },
            };
        if (operationId is "listRunEnvironments" or "listEnvironmentWorkspaceVolumes")
            return name switch
            {
                "limit" => new { type = "integer", minimum = 1, maximum = 100, @default = 25 },
                _ => new { type = "string", minLength = 1, maxLength = 1024 },
            };
        if ((operationId is "readEnvironmentSandbox" or "reconcileEnvironmentSandbox") &&
            name == "networkPolicyGeneration")
            return new { type = "integer", format = "int64", minimum = 1 };
        if (operationId == "readRuntimeObservationV2")
        {
            return name switch
            {
                "pageSize" => new { type = "integer", minimum = 1, maximum = 100, @default = 100 },
                "cursor" => new { type = "string", maxLength = 4096 },
                "attemptId" => new { type = "string", format = "uuid" },
                _ => new { type = "string" },
            };
        }
        if ((operationId is "readWorkspaceRepositoryTree" or "readWorkspaceRepositoryFile") && name == "ref")
            return new { type = "string", pattern = "^[a-fA-F0-9]{40}$" };
        if (operationId == "listWorkspaceRepositoryRefs" && name == "cursor")
            return new { type = "string", pattern = "^(?:[2-9]|[1-9][0-9]{1,3}|10000)$" };
        if (operationId == "listSourceControlOutputCaptures")
        {
            return name switch
            {
                "limit" => new { type = "integer", minimum = 1, maximum = 100, @default = 50 },
                "beforeCapturedAt" => new { type = "string", format = "date-time" },
                _ => new { type = "string" },
            };
        }

        // Reporting owners accept dates and explicitly offset timestamps, never local-time strings.
        if (operationId is "readProjectMetrics" or "readProjectUsage")
            return name == "bucket"
                ? new { type = "string", @enum = new[] { "day" }, @default = "day" }
                : new
                {
                    type = "string",
                    pattern = @"^\d{4}-\d{2}-\d{2}(T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2}))?$",
                    description = "ISO date or timestamp with explicit offset; UTC half-open range, at most 92 days."
                };

        if (operationId == "listProjectCastingProposals" && name == "limit")
            return new { type = "integer", minimum = 1, maximum = 100, @default = 50 };

        if (operationId is "listPlatformNativeAcsPolicyRevisions" or "listProjectNativeAcsPolicies" or
            "listProjectNativeAcsPolicyRevisions")
        {
            return name switch
            {
                "pageSize" => new { type = "integer", minimum = 1, maximum = 100, @default = 20 },
                "cursor" => new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = operationId == "listProjectNativeAcsPolicies" ? 4096 : 2048,
                },
                _ => new { type = "string" },
            };
        }
        if (operationId == "listProjectSkillInventory" && name == "pageSize")
            return new { type = "integer", minimum = 1, maximum = 50, @default = 25 };
        if (operationId == "listUserNotifications" && name == "pageSize")
            return new { type = "integer", minimum = 1, maximum = 100, @default = 25 };
        if (operationId == "listUserNotifications" && name == "includeDismissed")
            return new { type = "boolean", @default = false };
        if (operationId is "listProjectRuns" or "listChiefOfStaffConversations" && name == "pageSize")
            return new { type = "integer", minimum = 1, maximum = 100, @default = 25 };
        // Publish the owner's real limits and defaults so generated clients validate the same way.
        if (operationId is "listProjectIssues" or "listProjectPullRequests" && name == "pageSize")
            return new { type = "integer", minimum = 1, maximum = 100, @default = 25 };
        if (operationId == "listProjectIssues" && name == "state")
            return new
            {
                type = "string",
                description = "The stored issue state to list.",
                @enum = new[] { "open", "closed", "all" },
                @default = "open",
            };
        if (operationId == "listProjectPullRequests" && name == "state")
            return new
            {
                type = "string",
                description = "The recorded pull request state to list.",
                @enum = new[] { "open", "closed", "merged", "all" },
                @default = "open",
            };
        if (operationId == "listProjectRuns" && name == "state")
            return new
            {
                type = "string",
                description = "Comma-separated run states, or the open and terminal aliases.",
                pattern = "^(idle|active|blocked|completed|failed|indeterminate|cancelled|open|terminal)" +
                    "(,(idle|active|blocked|completed|failed|indeterminate|cancelled|open|terminal))*$",
            };
        if (operationId == "listProjectRuns" && name == "startedBy")
            return new
            {
                type = "string",
                description = "Filter to runs started by the authenticated caller's exact issuer and subject.",
                @enum = new[] { "me" },
            };
        if (operationId == "searchProjectKnowledge" && name == "state")
            return new
            {
                type = "string",
                description = "Only pending proposals; requires kind=proposal.",
                @enum = new[] { "pending" },
            };

        if ((operationId is "removeMarketplaceSource" or "revokeProjectRoleAssignment" && name == "expectedRevision") ||
            (operationId == "removeChiefOfStaffPriorityLink" && name == "expectedRevision") ||
            (operationId == "browseMarketplaceSource" && name == "expectedSourceRevision"))
            return Int();

        return name switch
        {
            "limit" or "page" or "pageSize" or "maxItems" or "maxTokens" or "maximumEvents" or
                "maximumDurationSeconds" or "revision" => new { type = "integer" },
            "includeInactive" => new { type = "boolean" },
            "kind" => Enum("memory", "proposal", "decision", "sessionContext"),
            _ => new { type = "string" },
        };
    }

    private static OperationContract GetContract(GatewayRoute route) =>
        OperationContracts.TryGetValue(route.OperationId, out var contract)
            ? contract
            : throw new InvalidOperationException(
                $"The Gateway route '{route.OperationId}' has no OpenAPI contract.");

    /// <summary>Throws when a schema reference does not name a schema in the document.</summary>
    private static void ValidateSchemaReferences(IReadOnlyDictionary<string, object> schemas)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(schemas, JsonOptions));
        ValidateSchemaReferences(document.RootElement, schemas);
    }

    private static void ValidateSchemaReferences(
        JsonElement element,
        IReadOnlyDictionary<string, object> schemas)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("$ref", out var reference))
            {
                const string prefix = "#/components/schemas/";
                var value = reference.GetString();
                if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) ||
                    !schemas.ContainsKey(value[prefix.Length..]))
                    throw new InvalidOperationException($"The OpenAPI schema reference '{value}' is invalid.");
            }
            foreach (var property in element.EnumerateObject())
                ValidateSchemaReferences(property.Value, schemas);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                ValidateSchemaReferences(item, schemas);
        }
    }

    private static OperationContract C(
        string? requestSchema,
        string? responseSchema,
        params string[] successStatuses) =>
        new(requestSchema, responseSchema, successStatuses);

    private static Dictionary<string, object> CreateSchemas() => new(StringComparer.Ordinal)
    {
        ["Problem"] = Obj(["title", "status", "code"],
            ("type", Str()), ("title", Str()), ("status", Int()), ("detail", Str()), ("code", Str())),

        ["BacklogTaskReference"] = StrictObj(["projectId", "taskId"], ("projectId", Str()), ("taskId", Str())),
        ["BacklogIssues"] = StrictObj(["issues"], ("issues", Arr(Ref("BacklogIssue")))),
        ["BacklogIssue"] = StrictObj(["code", "path", "message"], ("code", Str()), ("path", Str()), ("message", Str())),
        ["SourceControlRepositoryIdentity"] = Obj(["owner", "name"], ("owner", Str()), ("name", Str())),
        ["IssueSyncSettings"] = Obj(["enabled", "grantId", "intervalSeconds", "maxItems", "maxCycleSeconds"],
            ("enabled", Bool()), ("grantId", Uuid()), ("intervalSeconds", Int()),
            ("maxItems", Int()), ("maxCycleSeconds", Int())),
        ["IssueSyncProjectProof"] = Obj(["projectId", "tenantId", "creatorId", "connectionId", "repository"],
            ("projectId", Str()), ("tenantId", Str()), ("creatorId", Uuid()), ("connectionId", Str()),
            ("repository", Ref("SourceControlRepositoryIdentity"))),
        ["IssueSyncGrantReceipt"] = Obj(["grantId", "project", "active"],
            ("grantId", Uuid()), ("project", Ref("IssueSyncProjectProof")), ("active", Bool())),
        ["IssueSyncProject"] = Obj(["projectId", "tenantId", "revision", "settings", "grantProof",
                "nextCycleAt", "status", "importPage", "taskCursor"],
            ("projectId", Str()), ("tenantId", Str()), ("revision", Int()),
            ("settings", Ref("IssueSyncSettings")), ("grantProof", Ref("IssueSyncGrantReceipt")),
            ("nextCycleAt", Date()), ("lastCycleAt", NullableDate()), ("status", Str()),
            ("errorCode", NullableStr()), ("importPage", Int()), ("taskCursor", Str())),
        ["ConfigureIssueSyncRequest"] = Obj(["expectedRevision", "settings"],
            ("expectedRevision", Int()), ("settings", Ref("IssueSyncSettings"))),
        ["CreateIssueSyncGrant"] = Obj(["selectionCode"], ("selectionCode", Str())),
        ["IssueSyncGrantRevocation"] = Obj(["revoked"], ("revoked", Bool())),
        ["ProjectTeamSyncChangeSummary"] = StrictObj(["path", "kind"],
            ("path", Str()), ("kind", Enum("added", "modified", "removed"))),
        ["ProjectTeamSyncStatusResponse"] = StrictObj(
            ["configurationRevision", "changeSetHash", "nothingToSync", "changes"],
            ("configurationRevision", new { type = "integer", minimum = 1 }),
            ("changeSetHash", Str()), ("nothingToSync", Bool()),
            ("changes", Arr(Ref("ProjectTeamSyncChangeSummary")))),
        ["ProjectTeamSyncCommitCommand"] = StrictObj(
            ["expectedChangeSetHash", "expectedConfigurationRevision"],
            ("expectedChangeSetHash", new { type = "string", pattern = "^[a-f0-9]{64}$" }),
            ("expectedConfigurationRevision", new { type = "integer", minimum = 1 }),
            ("message", Nullable(new { type = "string", maxLength = 200 }))),
        ["ProjectTeamSyncCommitResponse"] = StrictObj(["commitId", "branch", "htmlUrl"],
            ("commitId", Str()), ("branch", Str()), ("htmlUrl", new { type = "string", format = "uri" })),
        ["SourceControlWorkspaceRef"] = StrictObj(
            ["name", "kind", "commitSha", "isDefault"],
            ("name", Str()), ("kind", Enum("branch", "tag")),
            ("commitSha", new { type = "string", pattern = "^[a-fA-F0-9]{40}$" }),
            ("isDefault", Bool())),
        ["SourceControlWorkspaceRefsPage"] = StrictObj(
            ["repository", "defaultBranch", "items", "nextCursor"],
            ("repository", Str()), ("defaultBranch", Str()),
            ("items", Arr(Ref("SourceControlWorkspaceRef"))),
            ("nextCursor", NullableStr())),
        ["SourceControlWorkspaceTreeNode"] = StrictObj(
            ["path", "kind", "size", "blobSha"],
            ("path", Str()),
            ("kind", Enum("directory", "file", "symbolicLink", "submodule", "unsupported")),
            ("size", Nullable(new { type = "integer", format = "int64", minimum = 0 })),
            ("blobSha", Nullable(new { type = "string", pattern = "^[a-fA-F0-9]{40}$" }))),
        ["SourceControlWorkspaceTree"] = StrictObj(
            ["repository", "reference", "commitSha", "items"],
            ("repository", Str()), ("reference", Str()),
            ("commitSha", new { type = "string", pattern = "^[a-fA-F0-9]{40}$" }),
            ("items", Arr(Ref("SourceControlWorkspaceTreeNode")))),
        ["SourceControlWorkspaceFile"] = StrictObj(
            ["repository", "path", "commitSha", "content", "isBinary", "language", "size"],
            ("repository", Str()), ("path", Str()),
            ("commitSha", new { type = "string", pattern = "^[a-fA-F0-9]{40}$" }),
            ("content", NullableStr()), ("isBinary", Bool()), ("language", NullableStr()),
            ("size", new { type = "integer", minimum = 0, maximum = 1048576 })),
        ["BacklogRepositoryIdentity"] = StrictObj(["owner", "name"], ("owner", Str()), ("name", Str())),
        ["BacklogRepositoryIssueLink"] = StrictObj(["providerId", "repository", "issueNumber"],
            ("providerId", Str()), ("repository", Ref("BacklogRepositoryIdentity")), ("issueNumber", Int())),
        ["BacklogTaskContent"] = StrictObj(["title"], ("title", Str()), ("description", NullableStr()),
            ("lifecycle", Enum("open", "closed")), ("repositoryIssue", Nullable(Ref("BacklogRepositoryIssueLink")))),
        ["BacklogTaskSnapshot"] = StrictObj(
            ["reference", "revision", "state", "isArchived", "isAutomationInvocationPending", "title", "lifecycle", "position"],
            ("reference", Ref("BacklogTaskReference")), ("revision", Int()),
            ("state", Enum("backlog", "ready", "claimed")), ("isArchived", Bool()),
            ("isAutomationInvocationPending", Bool()), ("title", Str()), ("description", NullableStr()),
            ("lifecycle", Enum("open", "closed")), ("repositoryIssue", Nullable(Ref("BacklogRepositoryIssueLink"))),
            ("position", Int())),
        ["BacklogDependencyEdge"] = StrictObj(["task", "prerequisite"],
            ("task", Ref("BacklogTaskReference")), ("prerequisite", Ref("BacklogTaskReference"))),
        ["BacklogGraph"] = StrictObj(["projectId", "revision", "tasks", "dependencies", "snapshot"],
            ("projectId", Str()), ("revision", Int()), ("tasks", Arr(Ref("BacklogTaskSnapshot"))),
            ("dependencies", Arr(Ref("BacklogDependencyEdge"))),
            ("snapshot", Ref("BacklogDependencyGraphSnapshot"))),
        ["BacklogDependencyGraphSnapshot"] = StrictObj(["projectId", "revision", "tasks", "dependencies"],
            ("projectId", Str()), ("revision", Int()), ("tasks", Arr(Ref("BacklogTaskSnapshot"))),
            ("dependencies", Arr(Ref("BacklogDependencyEdge")))),
        ["CaptureBacklogTaskRequest"] = StrictObj(["taskId", "content", "expectedGraphRevision"],
            ("taskId", Str()), ("content", Ref("BacklogTaskContent")), ("expectedGraphRevision", Int())),
        ["EditBacklogTaskContentRequest"] = StrictObj(["content", "expectedGraphRevision", "expectedTaskRevision"],
            ("content", Ref("BacklogTaskContent")), ("expectedGraphRevision", Int()), ("expectedTaskRevision", Int())),
        ["SetBacklogTaskStateRequest"] = StrictObj(
            ["state", "expectedGraphRevision", "expectedTaskRevision"],
            ("state", Enum("backlog", "ready")),
            ("expectedGraphRevision", Int()),
            ("expectedTaskRevision", Int())),
        ["SetBacklogTaskPositionRequest"] = StrictObj(
            ["state", "position", "expectedGraphRevision", "expectedTaskRevision"],
            ("state", Enum("backlog", "ready")), ("position", Int()),
            ("expectedGraphRevision", Int()), ("expectedTaskRevision", Int())),
        ["BacklogTaskRevisionRequest"] = StrictObj(
            ["expectedGraphRevision", "expectedTaskRevision"],
            ("expectedGraphRevision", Int()),
            ("expectedTaskRevision", Int())),
        ["BacklogGraphRevisionRequest"] = StrictObj(
            ["expectedGraphRevision"], ("expectedGraphRevision", Int())),
        ["ClaimBacklogTaskRequest"] = StrictObj(
            ["expectedGraphRevision", "expectedTaskRevision", "idempotencyKey"],
            ("expectedGraphRevision", Int()),
            ("expectedTaskRevision", Int()),
            ("idempotencyKey", new { type = "string", minLength = 1, maxLength = 128 })),
        ["BacklogTaskClaimReceipt"] = StrictObj(
            ["task", "taskRevision", "claimId", "phase", "runId", "rootSessionId", "selectionHash",
                "executionFence", "decisionStateVersion"],
            ("task", Ref("BacklogTaskReference")),
            ("taskRevision", Int()),
            ("claimId", Uuid()),
            ("phase", Enum("preparing", "confirmed")),
            ("runId", Str()),
            ("rootSessionId", Str()),
            ("selectionHash", Str()),
            ("executionFence", Int()),
            ("decisionStateVersion", Int())),
        ["BacklogWorkPlanPromotionPreviewItem"] = StrictObj(
            ["workPlanItemId", "title", "task", "dependsOn"],
            ("workPlanItemId", Str()), ("title", Str()), ("task", Str()), ("dependsOn", Arr(Str()))),
        ["BacklogWorkPlanPromotionPreview"] = StrictObj(
            ["rootSessionId", "workPlanId", "decisionStateVersion", "executionFence", "items"],
            ("rootSessionId", Str()), ("workPlanId", Str()), ("decisionStateVersion", Int()),
            ("executionFence", Int()), ("items", Arr(Ref("BacklogWorkPlanPromotionPreviewItem")))),
        ["PromoteBacklogWorkPlanRequest"] = StrictObj(
            ["rootSessionId", "workPlanId", "expectedDecisionStateVersion", "expectedExecutionFence",
                "expectedGraphRevision", "idempotencyKey"],
            ("rootSessionId", Str()), ("workPlanId", Str()), ("expectedDecisionStateVersion", Int()),
            ("expectedExecutionFence", Int()), ("expectedGraphRevision", Int()),
            ("idempotencyKey", new { type = "string", minLength = 1, maxLength = 128 })),
        ["BacklogPromotedTask"] = StrictObj(
            ["taskId", "workItemId"], ("taskId", Str()), ("workItemId", Str())),
        ["BacklogPlanPromotion"] = StrictObj(
            ["promotionId", "projectId", "runId", "rootSessionId", "workPlanId", "workflowId",
                "workflowRevision", "decisionStateVersion", "executionFence", "graphRevision", "promotedAt", "tasks"],
            ("promotionId", Uuid()), ("projectId", Str()), ("runId", Str()), ("rootSessionId", Str()),
            ("workPlanId", Str()), ("workflowId", Str()), ("workflowRevision", Str()),
            ("decisionStateVersion", Int()), ("executionFence", Int()), ("graphRevision", Int()),
            ("promotedAt", new { type = "string", format = "date-time" }),
            ("tasks", Arr(Ref("BacklogPromotedTask")))),

        ["ProjectSummary"] = Obj(["projectId", "name", "state", "revision", "configurationRevision", "createdAt", "updatedAt", "effectiveRoles"],
            ("projectId", Str()), ("name", Str()), ("state", Enum("active", "archived")),
            ("revision", Int()), ("configurationRevision", Int()), ("createdAt", Date()), ("updatedAt", Date()),
            ("effectiveRoles", Arr(Ref("EffectiveProjectRole")))),
        ["ProjectSummaryList"] = Arr(Ref("ProjectSummary")),
        ["EffectiveProjectRole"] = Obj(["resourceType", "resourceId", "role"],
            ("resourceType", Enum("tenant", "project")), ("resourceId", Str()),
            ("role", Enum("tenantAdmin", "owner", "contributor", "viewer", "orchestrator"))),
        ["CreateProjectRequest"] = Obj(["name"], ("name", Str())),
        ["P1ProjectSetupReceipt"] = StrictObj(
            ["invocationId", "issuer", "subject", "tenantId", "membershipId", "membershipRevision",
                "projectId", "createdByActorId", "projectRevision", "projectConfigurationRevision",
                "assignmentId", "assignmentRevision", "authorityAuditEventId", "createdAt",
                "ownerAssignmentId", "ownerAssignmentRevision", "ownerAuthorityAuditEventId"],
            ("invocationId", Uuid()), ("issuer", Str()), ("subject", Str()), ("tenantId", Str()),
            ("membershipId", Uuid()), ("membershipRevision", Int()), ("projectId", Str()),
            ("createdByActorId", Str()), ("projectRevision", Int()), ("projectConfigurationRevision", Int()),
            ("assignmentId", Uuid()), ("assignmentRevision", Int()), ("authorityAuditEventId", Uuid()),
            ("createdAt", Date()), ("ownerAssignmentId", Uuid()), ("ownerAssignmentRevision", Int()),
            ("ownerAuthorityAuditEventId", Uuid())),
        ["UpdateProjectRequest"] = Obj(["expectedRevision", "name", "state"],
            ("expectedRevision", Int()), ("name", Str()), ("state", Enum("active", "archived"))),
        ["AssignProjectRoleRequest"] = StrictObj(["principalId", "role"],
            ("principalId", Str()), ("role", Enum("owner", "contributor", "viewer", "orchestrator"))),
        ["ProjectRoleAssignmentList"] = Obj(["projectId", "assignments"],
            ("projectId", Str()), ("assignments", Arr(Ref("ProjectRoleAssignmentSummary")))),
        ["ProjectSetupAuthorityAuditRead"] = StrictObj(
            ["invocationId", "complete", "truncated", "records"],
            ("invocationId", Uuid()), ("complete", Bool()), ("truncated", Bool()),
            ("records", BoundedArray(Ref("ProjectSetupAuthorityAuditEvent"), 0, 32))),
        ["ProjectSetupAuthorityAuditEvent"] = StrictObj(
            ["eventId", "eventType", "assignmentId", "resourceType", "resourceId", "role", "revision", "actor", "createdAt"],
            ("eventId", Uuid()),
            ("eventType", Enum("membership_granted", "membership_revoked", "role_assigned", "role_revoked")),
            ("assignmentId", Nullable(Uuid())),
            ("resourceType", Nullable(Enum("platform", "tenant", "project"))),
            ("resourceId", NullableStr()),
            ("role", Nullable(Enum("platformAdmin", "tenantAdmin", "owner", "contributor", "viewer", "orchestrator"))),
            ("revision", Int()), ("actor", Str()), ("createdAt", Date())),
        ["ProjectRoleAssignmentSummary"] = Obj(
            ["assignmentId", "principalId", "role", "revision", "createdBy", "createdAt"],
            ("assignmentId", Uuid()), ("principalId", Str()),
            ("role", Enum("owner", "contributor", "viewer", "orchestrator")),
            ("revision", Int()), ("createdBy", Str()), ("createdAt", Date())),
        ["ProjectRoleAssignment"] = Obj(
            ["assignmentId", "projectId", "principalId", "role", "state", "revision", "grantedBy", "grantedAt",
                "revokedBy", "revokedAt"],
            ("assignmentId", Uuid()), ("projectId", Str()), ("principalId", Str()),
            ("role", Enum("owner", "contributor", "viewer", "orchestrator")),
            ("state", Enum("active", "revoked")), ("revision", Int()), ("grantedBy", Str()),
            ("grantedAt", Date()), ("revokedBy", NullableStr()), ("revokedAt", Nullable(Date()))),
        ["ProjectAuthorizationContext"] = Obj(
            ["contractVersion", "issuer", "actorId", "tenantId", "membershipRevision", "boundProjectId", "boundRunId", "effectiveAuthority"],
            ("contractVersion", Int()), ("issuer", Str()), ("actorId", Str()), ("tenantId", Str()),
            ("membershipRevision", Int()), ("boundProjectId", NullableStr()), ("boundRunId", NullableStr()),
            ("effectiveAuthority", Arr(Ref("EffectiveProjectAuthorization")))),
        ["AuthorizationTargetContext"] = StrictObj(
            ["contractVersion", "issuer", "actorId", "tenantId", "membershipRevision", "boundProjectId",
                "boundRunId", "effectiveAuthority", "installationId"],
            ("contractVersion", new { type = "integer", @const = 1 }),
            ("issuer", new { type = "string", minLength = 1 }),
            ("actorId", new { type = "string", minLength = 1 }),
            ("tenantId", new { type = "string", minLength = 1 }),
            ("membershipRevision", new { type = "integer", format = "int64", minimum = 1 }),
            ("boundProjectId", new { type = "null" }), ("boundRunId", new { type = "null" }),
            ("effectiveAuthority", Arr(Ref("TargetContextEffectiveAuthority"))),
            ("installationId", new { type = "string", format = "uuid", pattern = "^(?!00000000-0000-0000-0000-000000000000(?![\\s\\S]))[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![\\s\\S])" })),
        ["TargetContextEffectiveAuthority"] = StrictObj(
            ["resourceType", "resourceId", "permissions"],
            ("resourceType", Enum("platform", "tenant", "project")),
            ("resourceId", new { type = "string", minLength = 1 }),
            ("permissions", Arr(Ref("TargetContextPermission")))),
        ["TargetContextPermission"] = StrictObj(["permission", "roleRevision"],
            ("permission", Enum("readProjects", "writeProjects", "createProjects", "readRunSelection",
                "acceptRunSelection", "accessPrivateKnowledge", "readPlatformRuntimeDefaults",
                "writePlatformRuntimeDefaults", "cancelRun")),
            ("roleRevision", new { type = "integer", format = "int64", minimum = 1 })),
        ["AuthorizationTargetContextError"] = StrictObj(["type", "title", "status", "code"],
            ("type", new { type = "string", @const = "about:blank" }),
            ("title", Str()), ("status", Int()), ("code", Str())),
        ["EffectiveProjectAuthorization"] = Obj(
            ["resourceType", "resourceId", "permissions"],
            ("resourceType", Enum("platform", "tenant", "project")), ("resourceId", Str()),
            ("permissions", Arr(Ref("ProjectAuthorizationPermissionGrant")))),
        ["ProjectAuthorizationPermissionGrant"] = Obj(
            ["permission", "roleRevision"],
            ("permission", Enum("readProjects", "writeProjects", "createProjects", "readRunSelection",
                "acceptRunSelection", "accessPrivateKnowledge", "readPlatformRuntimeDefaults",
                "writePlatformRuntimeDefaults")),
            ("roleRevision", Int())),
        ["VersionedProjectConfiguration"] = Obj(["projectId", "revision", "configuration", "updatedByActorId", "createdAt"],
            ("projectId", Str()), ("revision", Int()), ("configuration", Ref("ProjectConfiguration")),
            ("updatedByActorId", Str()), ("createdAt", Date())),
        ["UpdateProjectConfigurationResponse"] = Obj(["projectId", "revision", "configuration", "updatedByActorId", "createdAt"],
            ("projectId", Str()), ("revision", Int()), ("configuration", Ref("ProjectConfiguration")),
            ("updatedByActorId", Str()), ("createdAt", Date()),
            ("charterScan", Ref("ProjectCharterScanResultV1"))),
        ["ProjectCharterScanResultV1"] = new
        {
            oneOf = new[]
            {
                Ref("ProjectCharterScanCompletedV1"),
                Ref("ProjectCharterScanUnavailableV1"),
            },
        },
        ["ProjectCharterScanCompletedV1"] = StrictObj(["agentId", "status", "report"],
            ("agentId", Str()),
            ("status", Const("completed")),
            ("report", Ref("PromptContentScanReportV1"))),
        ["ProjectCharterScanUnavailableV1"] = StrictObj(["agentId", "status", "code"],
            ("agentId", Str()),
            ("status", Const("unavailable")),
            ("code", Const("charter_scan_unavailable"))),
        ["PromptContentScanReportV1"] = Obj(
            ["contractVersion", "inputKind", "source", "inputSha256", "inputByteCount",
                "scannerPackage", "scannerPackageVersion", "vectorSetRevision", "policyRevision",
                "evaluatedAt", "status", "score", "grade", "coveredVectorCount", "vectorCount",
                "meetsRecommendedThreshold", "findings", "errorCode"],
            ("contractVersion", Int()),
            ("inputKind", Enum("ProjectCharter", "SkillMarkdown", "SkillInstructions", "SkillResource")),
            ("source", Ref("PromptContentScanSourceV1")),
            ("inputSha256", Str()),
            ("inputByteCount", Int()),
            ("scannerPackage", Str()),
            ("scannerPackageVersion", Str()),
            ("vectorSetRevision", Str()),
            ("policyRevision", Str()),
            ("evaluatedAt", Date()),
            ("status", Enum("Completed", "EvaluatorError")),
            ("score", NullableInt()),
            ("grade", NullableStr()),
            ("coveredVectorCount", NullableInt()),
            ("vectorCount", NullableInt()),
            ("meetsRecommendedThreshold", NullableBool()),
            ("findings", Arr(Ref("PromptContentScanFindingV1"))),
            ("errorCode", NullableStr())),
        ["PromptContentScanSourceV1"] = Obj(
            ["ownerKind", "ownerId", "ownerRevision", "relativePath", "provenance",
                "sourceRevision", "resolvedCommitSha"],
            ("ownerKind", Enum("ProjectConfiguration", "SkillContent")),
            ("ownerId", Str()),
            ("ownerRevision", Int()),
            ("relativePath", Str()),
            ("provenance", Enum("Authored", "Git")),
            ("sourceRevision", NullableStr()),
            ("resolvedCommitSha", NullableStr())),
        ["PromptContentScanFindingV1"] = Obj(["vectorId", "owaspCategory"],
            ("vectorId", Str()),
            ("owaspCategory", Str())),
        ["ProjectConfigurationChoices"] = Obj(
            ["projectId", "projectConfigurationRevision", "platformRuntimeRevision", "models", "providers",
                "effectiveFallbackReferences", "availablePlatformProviders"],
            ("projectId", Str()), ("projectConfigurationRevision", Int()), ("platformRuntimeRevision", Int()),
            ("models", Ref("ProjectModelChoices")), ("providers", Ref("ProjectProviderChoices")),
            ("effectiveFallbackReferences", Arr(Str())),
            ("availablePlatformProviders", Arr(Ref("ProjectAvailablePlatformProvider")))),
        ["ProjectAvailablePlatformProvider"] = Obj(
            ["id", "name", "type", "model", "reasoningEfforts", "isActive", "reference"],
            ("id", Str()),
            ("name", Str()),
            ("type", Enum("openai", "azure", "anthropic")),
            ("model", Str()),
            ("reasoningEfforts", Arr(Enum(ReasoningEffortValues))),
            ("isActive", Bool()),
            ("reference", NullableStr())),
        ["HostedModelReasoningCatalogV1"] = Obj(
            ["contractVersion", "projectId", "projectConfigurationRevision", "bindingsRevision", "state",
                "unavailableReason", "models"],
            ("contractVersion", Int()), ("projectId", Str()), ("projectConfigurationRevision", Int()),
            ("bindingsRevision", Str()), ("state", Enum("available", "unavailable")),
            ("unavailableReason", NullableStr()),
            ("models", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Ref("HostedModelReasoningModelV1"),
            })),
        ["HostedModelReasoningModelV1"] = Obj(
            ["state", "unavailableReason", "reasoningEfforts"],
            ("state", Enum("available", "unavailable")), ("unavailableReason", NullableStr()),
            ("reasoningEfforts", Arr(Enum(ReasoningEffortValues)))),
        ["ProjectModelChoices"] = Obj(
            ["state", "unavailableReason", "runtimeEligibility", "bindingsRevision", "defaultReasoningEffort", "choices", "savedReferences"],
            ("state", Enum("available", "unavailable")),
            ("unavailableReason", Nullable(Enum("model_capability_catalog_unavailable"))),
            ("runtimeEligibility", Enum("verifiedAtRunStart")),
            ("bindingsRevision", new
            {
                type = new[] { "string", "null" },
                description = "Revision of the runtime model-binding copy the choices came from. Null while state is unavailable.",
            }),
            ("defaultReasoningEffort", Enum(ReasoningEffortValues)),
            ("choices", new
            {
                type = "array",
                items = Ref("ProjectModelChoice"),
                description = "Enabled runtime model bindings, ordered by reference. Disabled bindings and saved-only references are never listed. Empty while state is unavailable.",
            }),
            ("savedReferences", new
            {
                type = "array",
                items = Ref("ProjectModelReferenceChoice"),
                description = "References already saved in platform or project configuration. Saved does not mean eligible; the runtime verifies each reference when a run starts.",
            })),
        ["ProjectModelChoice"] = Obj(["reference", "sourceMode", "reasoningEffortSource", "reasoningEfforts"],
            ("reference", Str()),
            ("sourceMode", Enum("hostedCopilot", "byok")),
            ("reasoningEffortSource", Enum("modelBinding", "hostedModelCatalog", "verifiedAtRunStart")),
            ("reasoningEfforts", new
            {
                type = "array",
                items = Enum(ReasoningEffortValues),
                description = "Reasoning efforts configured for BYOK or verified from AgentHost's live hosted catalog. Hosted references without a matching publication use run-start verification and list no cached levels.",
            })),
        ["ProjectModelReferenceChoice"] = Obj(["reference", "sources"],
            ("reference", Str()),
            ("sources", Arr(Enum("platformDefault", "platformTask", "platformRole", "platformAgent", "projectSaved")))),
        ["ProjectProviderChoices"] = Obj(["projectOverridesSupported", "seams", "ignoredProjectOverrides"],
            ("projectOverridesSupported", Bool()), ("seams", Arr(Ref("ProjectProviderSeamChoice"))),
            ("ignoredProjectOverrides", Arr(ProviderSeamSchema()))),
        ["ProjectProviderSeamChoice"] = Obj(
            ["seam", "cardinality", "state", "unavailableReason", "providerIds"],
            ("seam", ProviderSeamSchema()),
            ("cardinality", Enum("exclusive", "orderedComposite", "platformSingleton", "layered", "keyedByMeterSource", "perApplication")),
            ("state", Enum("selected", "unavailable")),
            ("unavailableReason", Nullable(Enum("provider_not_registered", "provider_disabled"))),
            ("providerIds", Arr(Str()))),
        ["UpdateProjectConfigurationRequest"] = Obj(["expectedRevision", "configuration"],
            ("expectedRevision", Int()), ("configuration", Ref("ProjectConfiguration")),
            ("scanCharterAgentId", NullableStr())),
        ["CreateProjectCastingProposalRequest"] = StrictObj(["expectedConfigurationRevision", "draft"],
            ("expectedConfigurationRevision", Int()), ("draft", Ref("ProjectConfiguration"))),
        ["CreateScenarioProjectCastingProposalRequest"] = StrictObj(["expectedConfigurationRevision", "templateId"],
            ("expectedConfigurationRevision", Int()), ("templateId", Str()), ("universe", NullableStr())),
        ["CreateManualProjectCastingProposalRequest"] = StrictObj(["expectedConfigurationRevision", "roleIds"],
            ("expectedConfigurationRevision", Int()), ("roleIds", Arr(Str())), ("universe", NullableStr())),
        ["FormulateCastingProposalRequest"] = StrictObj(
            ["expectedConfigurationRevision", "runId", "sessionId", "idempotencyKey", "prompt", "goal",
                "teamSize", "intent", "preferredRoleIds"],
            ("expectedConfigurationRevision", Int()), ("runId", Str()), ("sessionId", Str()),
            ("idempotencyKey", new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9._:-]+$" }),
            ("prompt", new { type = "string", minLength = 1, maxLength = 16000 }),
            ("goal", new { type = "string", minLength = 1, maxLength = 4000 }),
            ("teamSize", new { type = "integer", minimum = 2, maximum = 10 }),
            ("intent", Enum("augment", "recast")), ("preferredRoleIds", Arr(Str())),
            ("universe", NullableStr())),
        ["AnalyzeCastingProposalRequest"] = StrictObj(
            ["expectedConfigurationRevision", "runId", "sessionId", "idempotencyKey", "prompt",
                "teamSize", "intent", "preferredRoleIds"],
            ("expectedConfigurationRevision", Int()), ("runId", Str()), ("sessionId", Str()),
            ("idempotencyKey", new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9._:-]+$" }),
            ("prompt", new { type = "string", minLength = 1, maxLength = 16000 }),
            ("teamSize", new { type = "integer", minimum = 2, maximum = 10 }),
            ("intent", Enum("augment", "recast")), ("preferredRoleIds", Arr(Str())),
            ("universe", NullableStr())),
        ["UpdateProjectCastingProposalRequest"] = StrictObj(["expectedDraftRevision", "draft"],
            ("expectedDraftRevision", Int()), ("draft", Ref("ProjectConfiguration"))),
        ["UpdateProjectCastingProposalMemberRoleRequest"] = StrictObj(
            ["expectedDraftRevision", "roleId"],
            ("expectedDraftRevision", Int()), ("roleId", Str()), ("customRoleTitle", NullableStr())),
        ["TransitionProjectCastingProposalRequest"] = StrictObj(["expectedDraftRevision"], ("expectedDraftRevision", Int())),
        ["ImportProjectCastingTransferRequest"] = StrictObj(["expectedConfigurationRevision", "transfer"],
            ("expectedConfigurationRevision", Int()), ("transfer", Ref("ProjectCastingTransfer"))),
        ["ProjectCastingProposal"] = StrictObj(
            ["proposalId", "projectId", "baseConfigurationRevision", "draftRevision", "state", "draft",
                "confirmedConfigurationRevision", "result", "transferProvenance", "createdByActorId", "createdAt",
                "updatedByActorId", "updatedAt", "generation"],
            ("proposalId", Uuid()), ("projectId", Str()), ("baseConfigurationRevision", Int()),
            ("draftRevision", Int()), ("state", Enum("pending", "confirmed", "rejected")),
            ("draft", Ref("ProjectConfiguration")), ("confirmedConfigurationRevision", Nullable(Int())),
            ("result", NullableRef("ProjectConfiguration")), ("transferProvenance", NullableRef("ProjectCastingTransferProvenance")),
            ("createdByActorId", Str()), ("createdAt", Date()), ("updatedByActorId", Str()), ("updatedAt", Date()),
            ("generation", NullableRef("ProjectCastingGenerationStatus"))),
        ["ProjectCastingGenerationStatus"] = StrictObj(
            ["requestId", "mode", "state", "failureCode", "createdAt", "updatedAt"],
            ("requestId", Uuid()), ("mode", Enum("formulate", "analyze")),
            ("state", Enum("pending", "completed", "failed", "stale", "cancelled")),
            ("failureCode", NullableStr()), ("createdAt", Date()), ("updatedAt", Date()),
            ("nativeCompletion", NullableRef("RuntimeRootTurnCompletionEvidence")),
            ("nativeReplay", NullableRef("RuntimeRootTurnReplayEvidence"))),
        ["ProjectCastingProposalList"] = Arr(Ref("ProjectCastingProposal")),
        ["ProjectCastingTransfer"] = StrictObj(
            ["formatVersion", "sourceProjectId", "sourceConfigurationRevision", "agentCharters", "casting", "contentDigest"],
            ("formatVersion", new { type = "integer", @const = 1 }), ("sourceProjectId", Str()),
            ("sourceConfigurationRevision", Int()), ("agentCharters", Arr(Ref("ProjectAgentCharter"))),
            ("casting", Arr(Ref("ProjectAgentCast"))), ("contentDigest", Str())),
        ["ProjectCastingTransferProvenance"] = StrictObj(
            ["formatVersion", "sourceProjectId", "sourceConfigurationRevision", "contentDigest"],
            ("formatVersion", new { type = "integer", @const = 1 }), ("sourceProjectId", Str()),
            ("sourceConfigurationRevision", Int()), ("contentDigest", Str())),
        ["ProjectCastingUniverseList"] = StrictObj(["universes"], ("universes", Arr(Str()))),
        ["ProjectCastingTemplateDefinition"] = StrictObj(["id", "title", "description", "roleIds"],
            ("id", Str()), ("title", Str()), ("description", Str()), ("roleIds", Arr(Str()))),
        ["ProjectCastingTemplateList"] = Arr(Ref("ProjectCastingTemplateDefinition")),
        ["ProjectCastingRoleDefinition"] = StrictObj(["id", "title", "summary", "responsibilities", "boundaries"],
            ("id", Str()), ("title", Str()), ("summary", Str()), ("responsibilities", Arr(Str())), ("boundaries", Arr(Str()))),
        ["ProjectCastingRoleList"] = Arr(Ref("ProjectCastingRoleDefinition")),
        ["MarketplaceSource"] = Obj(
            ["sourceId", "name", "repository", "requestedRef", "subpath", "revision", "state"],
            ("sourceId", Uuid()), ("name", Str()), ("repository", Str()), ("requestedRef", Str()),
            ("subpath", NullableStr()), ("revision", Int()), ("state", Enum("active", "removed"))),
        ["MarketplaceSourceList"] = Arr(Ref("MarketplaceSource")),
        ["SkillMarketplaceDefinition"] = Obj(
            ["name", "repository", "requestedRef", "subpath", "layoutNote", "sourceId"],
            ("name", Str()), ("repository", Str()), ("requestedRef", Str()), ("subpath", NullableStr()),
            ("layoutNote", NullableStr()), ("sourceId", NullableUuid())),
        ["SkillMarketplaceDefinitionList"] = Arr(Ref("SkillMarketplaceDefinition")),
        ["CreateMarketplaceSourceRequest"] = StrictObj(["repository"],
            ("name", NullableStr()), ("repository", Str()), ("requestedRef", NullableStr()),
            ("subpath", NullableStr())),
        ["UpdateMarketplaceSourceRequest"] = StrictObj(["expectedRevision", "repository"],
            ("expectedRevision", Int()), ("name", NullableStr()), ("repository", Str()),
            ("requestedRef", NullableStr()), ("subpath", NullableStr())),
        ["MarketplaceBrowseCandidate"] = Obj(["location", "name", "description"],
            ("location", Str()), ("name", Str()), ("description", NullableStr())),
        ["MarketplaceBrowsePage"] = Obj(
            ["sourceId", "sourceRevision", "requestedRef", "resolvedCommitSha", "candidates",
                "total", "page", "pageSize", "hasMore"],
            ("sourceId", Uuid()), ("sourceRevision", Int()), ("requestedRef", Str()),
            ("resolvedCommitSha", Str()), ("candidates", Arr(Ref("MarketplaceBrowseCandidate"))),
            ("total", Int()), ("page", Int()), ("pageSize", Int()), ("hasMore", Bool())),
        ["MarketplaceSkillPreviewRequest"] = StrictObj(
            ["expectedSourceRevision", "resolvedCommitSha", "selectedPath"],
            ("expectedSourceRevision", Int()), ("resolvedCommitSha", Str()), ("selectedPath", Str())),
        ["SkillTrustProjection"] = Obj(
            ["projectId", "skillId", "revision", "contentDigest", "sourceRevision",
                "resolvedCommitSha", "selectedPath", "state", "classification",
                "evidenceCreatedAt", "evidenceAgeSeconds", "isRevoked", "errorCode", "error"],
            ("projectId", Str()), ("skillId", NullableStr()), ("revision", NullableInt()),
            ("contentDigest", Str()), ("sourceRevision", NullableStr()),
            ("resolvedCommitSha", NullableStr()), ("selectedPath", NullableStr()),
            ("state", Str()), ("classification", NullableStr()),
            ("evidenceCreatedAt", NullableDate()), ("evidenceAgeSeconds", NullableInt()),
            ("isRevoked", Bool()), ("errorCode", NullableStr()), ("error", NullableStr())),
        ["MarketplaceSkillContentPreview"] = Obj(
            ["name", "description", "contentDigest", "resourceCount", "totalBytes", "trust"],
            ("name", Str()), ("description", Str()), ("contentDigest", Str()),
            ("resourceCount", Int()), ("totalBytes", Int()),
            ("trust", Ref("SkillTrustProjection"))),
        ["MarketplaceSkillImportRequest"] = StrictObj(
            ["expectedSourceRevision", "resolvedCommitSha", "selectedPath", "idempotencyKey",
                "expectedContentDigest"],
            ("expectedSourceRevision", Int()), ("resolvedCommitSha", Str()), ("selectedPath", Str()),
            ("idempotencyKey", Str()), ("expectedContentDigest", Str()),
            ("skillId", NullableStr()), ("expectedRevision", NullableInt())),
        ["ProjectSkillInventoryAssignment"] = StrictObj(
            ["skillId", "enabled", "order", "revision", "contentDigest", "agentIds"],
            ("skillId", Str()), ("enabled", Bool()), ("order", Int()), ("revision", NullableInt()),
            ("contentDigest", NullableStr()), ("agentIds", Nullable(Arr(Str())))),
        ["ProjectSkillInventoryRevision"] = StrictObj(
            ["skillId", "revision", "name", "description", "contentDigest", "resourceCount",
                "totalBytes", "createdByActorId", "createdAt", "sourceId", "sourceRevision",
                "requestedRef", "resolvedCommitSha", "selectedPath", "isRevoked", "revokedByActorId",
                "revokedAt"],
            ("skillId", Str()), ("revision", Int()), ("name", Str()), ("description", Str()),
            ("contentDigest", Str()), ("resourceCount", Int()), ("totalBytes", Int()),
            ("createdByActorId", Str()), ("createdAt", Date()), ("sourceId", NullableStr()),
            ("sourceRevision", NullableStr()), ("requestedRef", NullableStr()),
            ("resolvedCommitSha", NullableStr()), ("selectedPath", NullableStr()),
            ("isRevoked", Bool()), ("revokedByActorId", NullableStr()), ("revokedAt", NullableDate())),
        ["ProjectSkillInventoryPage"] = StrictObj(
            ["configurationRevision", "assignments", "revisions", "pageSize", "nextCursor"],
            ("configurationRevision", Int()), ("assignments", Arr(Ref("ProjectSkillInventoryAssignment"))),
            ("revisions", Arr(Ref("ProjectSkillInventoryRevision"))), ("pageSize", Int()),
            ("nextCursor", NullableStr())),
        ["ProjectAgentSuiteBlob"] = Obj(["digest", "mediaType", "size"],
            ("digest", Str()), ("mediaType", Str()), ("size", Int())),
        ["ProjectAgentSuiteBlocker"] = Obj(["code", "message"], ("code", Str()), ("message", Str())),
        ["ProjectAgentSuiteInvoke"] = Obj(["agent", "maxConcurrent", "maxDepth"],
            ("agent", Str()), ("maxConcurrent", Int()), ("maxDepth", Int())),
        ["ProjectAgentSuiteToolDependency"] = Obj(["toolProvider", "kind", "connectionId", "tools"],
            ("toolProvider", Str()), ("kind", Enum("remote-mcp", "bundled")), ("connectionId", NullableUuid()),
            ("tools", Arr(Str()))),
        ["ProjectAgentSuiteAgentMapping"] = Obj(
            ["nativeId", "manifestDigest", "instructionsDigest", "effectiveAgentId", "role", "platforms",
                "invokes", "toolDependencies", "policyDigest", "supported", "runnable", "blockers"],
            ("nativeId", Str()), ("manifestDigest", Str()), ("instructionsDigest", Str()),
            ("effectiveAgentId", Str()), ("role", Str()), ("platforms", Arr(Str())),
            ("invokes", Arr(Ref("ProjectAgentSuiteInvoke"))),
            ("toolDependencies", Arr(Ref("ProjectAgentSuiteToolDependency"))), ("policyDigest", NullableStr()),
            ("supported", Bool()), ("runnable", Bool()), ("blockers", Arr(Ref("ProjectAgentSuiteBlocker")))),
        ["ProjectAgentSuiteEgressRule"] = Obj(["address", "protocol", "port"],
            ("address", Str()), ("protocol", Str()), ("port", Int())),
        ["ProjectAgentSuitePolicy"] = Obj(
            ["digest", "mediaType", "version", "owningAgent", "egressAllow", "requiredCapabilities"],
            ("digest", Str()), ("mediaType", Str()), ("version", NullableStr()), ("owningAgent", Str()),
            ("egressAllow", Nullable(Arr(Ref("ProjectAgentSuiteEgressRule")))),
            ("requiredCapabilities", Arr(Str()))),
        ["ProjectAgentSuiteRemoteHeader"] = Obj(["name", "secretName", "secretKey"],
            ("name", Str()), ("secretName", Str()), ("secretKey", Str())),
        ["ProjectAgentSuiteRemoteMcp"] = Obj(
            ["transport", "endpointRef", "headers", "networkDestinationRefs", "connectMilliseconds",
                "requestMilliseconds"],
            ("transport", Str()), ("endpointRef", Str()), ("headers", Arr(Ref("ProjectAgentSuiteRemoteHeader"))),
            ("networkDestinationRefs", Arr(Str())), ("connectMilliseconds", Int()), ("requestMilliseconds", Int())),
        ["ProjectAgentSuiteDelegatedAuthorization"] = Obj(["service", "scope", "bindingRef"],
            ("service", Str()), ("scope", Str()), ("bindingRef", Str())),
        ["ProjectAgentSuiteTool"] = Obj(["name", "effect", "approval", "delegatedAuthorization"],
            ("name", Str()), ("effect", NullableStr()), ("approval", NullableStr()),
            ("delegatedAuthorization", NullableRef("ProjectAgentSuiteDelegatedAuthorization"))),
        ["ProjectAgentSuiteToolProvider"] = Obj(
            ["id", "version", "manifestDigest", "bundledVariants", "remote", "tools", "support"],
            ("id", Str()), ("version", Str()), ("manifestDigest", Str()), ("bundledVariants", Bool()),
            ("remote", NullableRef("ProjectAgentSuiteRemoteMcp")), ("tools", Arr(Ref("ProjectAgentSuiteTool"))),
            ("support", Enum("remote-mcp", "unsupported"))),
        ["ProjectAgentSuiteToolConnection"] = Obj(["toolProvider", "connectionId"],
            ("toolProvider", Str()), ("connectionId", Uuid())),
        ["ProjectAgentSuiteSkillBinding"] = Obj(["role", "skills"], ("role", Str()), ("skills", Arr(Str()))),
        ["ProjectAgentSuiteBlueprint"] = Obj(
            ["sourceBlueprintId", "displayName", "description", "workflows", "defaultWorkflow", "reviewPolicy",
                "sandboxProfile", "skillBindings"],
            ("sourceBlueprintId", NullableStr()), ("displayName", NullableStr()), ("description", NullableStr()),
            ("workflows", Arr(Str())), ("defaultWorkflow", Str()), ("reviewPolicy", Str()),
            ("sandboxProfile", Enum("default", "restricted")),
            ("skillBindings", Arr(Ref("ProjectAgentSuiteSkillBinding")))),
        ["ProjectAgentSuiteImport"] = Obj(
            ["recordVersion", "projectId", "sourceIdentity", "sourceFormat", "manifestDigest", "contentDigest",
                "suiteName", "suiteManifestDigest", "specVersion", "schemaCommit", "agents", "toolProviders",
                "policies", "toolConnections", "blueprint", "runtimeProfiles", "blobs"],
            ("recordVersion", Int()), ("projectId", Str()), ("sourceIdentity", Str()),
            ("sourceFormat", Enum("oci-layout-tar", "content-tar-gzip")), ("manifestDigest", NullableStr()),
            ("contentDigest", Str()), ("suiteName", Str()), ("suiteManifestDigest", Str()),
            ("specVersion", Str()), ("schemaCommit", Str()),
            ("agents", Arr(Ref("ProjectAgentSuiteAgentMapping"))),
            ("toolProviders", Arr(Ref("ProjectAgentSuiteToolProvider"))),
            ("policies", Arr(Ref("ProjectAgentSuitePolicy"))),
            ("toolConnections", Arr(Ref("ProjectAgentSuiteToolConnection"))),
            ("blueprint", Ref("ProjectAgentSuiteBlueprint")),
            ("runtimeProfiles", Arr(Str())), ("blobs", Arr(Ref("ProjectAgentSuiteBlob")))),
        ["ImportProjectAgentSuiteRequest"] = StrictObj(["expectedConfigurationRevision", "format", "archive"],
            ("expectedConfigurationRevision", Int()), ("format", Enum("oci-layout-tar", "content-tar-gzip")),
            ("archive", Str()), ("toolConnections", Arr(Ref("ProjectAgentSuiteToolConnection"))),
            ("blueprint", NullableRef("ProjectAgentSuiteBlueprint"))),
        ["ProjectAgentSuiteExport"] = StrictObj(
            ["format", "suiteName", "sourceConfigurationRevision", "archive"],
            ("format", Enum("content-tar-gzip")), ("suiteName", Str()),
            ("sourceConfigurationRevision", Int()),
            ("archive", new { type = "string", minLength = 1, maxLength = 6_990_508 })),
        // A blueprint skill binding the import couldn't apply, with its stable reason code.
        ["BlueprintUnresolvedSkillBinding"] = Obj(["role", "skillId", "code"],
            ("role", Str()), ("skillId", Str()),
            ("code", Enum("skill_not_installed", "skill_not_pinned", "skill_disabled"))),
        ["ProjectAgentSuiteImportResult"] = Obj(["import", "proposal", "unresolvedSkillBindings"],
            ("import", Ref("ProjectAgentSuiteImport")), ("proposal", NullableRef("ProjectCastingProposal")),
            ("unresolvedSkillBindings", Arr(Ref("BlueprintUnresolvedSkillBinding")))),
        ["ProjectAgentSuiteAgentPolicy"] = Obj(["effectiveAgentId", "sourceIdentity", "policy"],
            ("effectiveAgentId", Str()), ("sourceIdentity", Str()),
            ("policy", NullableRef("ProjectAgentSuitePolicy"))),
        ["SkillContentResourceRequest"] = StrictObj(["relativePath", "content"],
            ("relativePath", Str()), ("content", Base64Bytes())),
        ["SkillContentCandidateRequest"] = StrictObj(["skillMarkdown", "resources"],
            ("skillMarkdown", Base64Bytes()),
            ("resources", BoundedArray(Ref("SkillContentResourceRequest"), 0, 64))),
        ["PreviewSkillContentRequest"] = StrictObj(["candidate"],
            ("candidate", Ref("SkillContentCandidateRequest"))),
        ["SkillContentPreview"] = Obj(
            ["name", "description", "contentDigest", "resourceCount", "totalBytes"],
            ("name", Str()), ("description", Str()), ("contentDigest", Str()),
            ("resourceCount", Int()), ("totalBytes", Int())),
        ["SkillPackageFileRequest"] = StrictObj(["relativePath", "content"],
            ("relativePath", Str()), ("content", Base64Bytes())),
        ["SkillPackageDraftRequest"] = StrictObj(["name", "instructions"],
            ("name", Str()), ("description", NullableStr()), ("instructions", Str())),
        ["PackageSkillContentRequest"] = StrictObj([],
            ("files", Nullable(BoundedArray(Ref("SkillPackageFileRequest"), 1, 1024))),
            ("archive", Nullable(Base64Bytes())),
            ("draft", NullableRef("SkillPackageDraftRequest"))),
        ["SkillContentPackage"] = Obj(
            ["location", "candidate", "preview", "error", "skippedPaths"],
            ("location", Str()), ("candidate", NullableRef("SkillContentCandidateRequest")),
            ("preview", NullableRef("SkillContentPreview")), ("error", NullableStr()),
            ("skippedPaths", Arr(Str()))),
        ["SkillContentPackageResult"] = Obj(["skills"],
            ("skills", Arr(Ref("SkillContentPackage")))),
        ["RevokeSkillRevisionRequest"] = StrictObj(["reason"], ("reason", Str())),
        ["AcceptedRunSkillRefreshPolicyPin"] = StrictObj(
            ["policyId", "revision", "contentSha256"],
            ("policyId", Str()), ("revision", Int()), ("contentSha256", Str())),
        ["AcceptedRunSkillRefreshAssignment"] = Obj(
            ["skillId", "revision", "contentDigest", "classification", "refreshEligible"],
            ("skillId", Str()), ("revision", Int()), ("contentDigest", Str()),
            ("classification", Str()), ("refreshEligible", Bool())),
        ["AcceptedRunSkillRefreshInputsResponse"] = Obj(
            ["platformPolicy", "projectPolicy", "assignments"],
            ("platformPolicy", Ref("AcceptedRunSkillRefreshPolicyPin")),
            ("projectPolicy", NullableRef("AcceptedRunSkillRefreshPolicyPin")),
            ("assignments", Arr(Ref("AcceptedRunSkillRefreshAssignment")))),
        ["RefreshAcceptedRunSkillRequest"] = StrictObj(
            ["skillId", "revision", "contentDigest", "expectedPlatformPolicy",
             "idempotencyKey", "reason", "correlationId"],
            ("skillId", Str()), ("revision", Int()), ("contentDigest", Str()),
            ("expectedPlatformPolicy", Ref("AcceptedRunSkillRefreshPolicyPin")),
            ("expectedProjectPolicy", NullableRef("AcceptedRunSkillRefreshPolicyPin")),
            ("idempotencyKey", Str()), ("reason", Str()), ("correlationId", Str())),
        ["AcceptedRunSkillRefreshReceipt"] = Obj(
            ["evidenceId", "admissionId", "platformPolicy", "projectPolicy", "observedAt", "replayed"],
            ("evidenceId", Str()), ("admissionId", Str()),
            ("platformPolicy", Ref("AcceptedRunSkillRefreshPolicyPin")),
            ("projectPolicy", NullableRef("AcceptedRunSkillRefreshPolicyPin")),
            ("observedAt", Date()), ("replayed", Bool())),
        ["SkillContentSourceSelection"] = StrictObj(
            ["sourceId", "sourceRevision", "requestedRef", "resolvedCommitSha", "selectedPath"],
            ("sourceId", Str()), ("sourceRevision", Str()), ("requestedRef", Str()),
            ("resolvedCommitSha", Str()), ("selectedPath", Str())),
        ["ImportSkillContentRequest"] = StrictObj(
            ["idempotencyKey", "expectedContentDigest", "candidate"],
            ("idempotencyKey", Str()), ("expectedContentDigest", Str()), ("skillId", NullableStr()),
            ("expectedRevision", NullableInt()), ("source", NullableRef("SkillContentSourceSelection")),
            ("candidate", Ref("SkillContentCandidateRequest"))),
        ["SkillContentImportReceipt"] = Obj(
            ["skillId", "revision", "name", "description", "contentDigest", "resourceCount", "totalBytes"],
            ("skillId", Str()), ("revision", Int()), ("name", Str()), ("description", Str()),
            ("contentDigest", Str()), ("resourceCount", Int()), ("totalBytes", Int())),
        ["UpdateSkillAssignmentRequest"] = StrictObj(
            ["expectedProjectConfigurationRevision", "revision", "contentDigest", "enabled", "order", "agentIds"],
            ("expectedProjectConfigurationRevision", Int()), ("revision", Int()), ("contentDigest", Str()),
            ("enabled", Bool()), ("order", Int()), ("agentIds", Arr(Str()))),
        ["ProjectConfiguration"] = Obj([],
            ("modelSelection", NullableRef("ModelSelectionSettings")),
            ("modelTaskOverrides", Arr(Ref("ModelTaskSelectionOverride"))),
            ("modelRoleOverrides", Arr(Ref("ModelRoleSelectionOverride"))),
            ("modelAgentOverrides", Arr(Ref("ModelAgentSelectionOverride"))),
            ("providerOverrides", new
            {
                type = "array",
                items = Ref("ProjectProviderOverride"),
                description = "Project provider overrides are unsupported. Writes must send an empty array; any non-empty value returns 400. The owner keeps legacy stored values unchanged, and run selection ignores them.",
            }),
            ("orderedProviderOverrides", new
            {
                type = "array",
                items = Ref("ProjectOrderedProviderOverride"),
                description = "Project provider overrides are unsupported. Writes must send an empty array; any non-empty value returns 400. The owner keeps legacy stored values unchanged, and run selection ignores them.",
            }),
            ("agentCharters", Arr(Ref("ProjectAgentCharter"))),
            ("casting", Arr(Ref("ProjectAgentCast"))),
            ("castingUniverse", NullableStr()),
            ("blueprintWorkflowReferences", Arr(Ref("BlueprintWorkflowReference"))),
            ("defaultWorkflowId", NullableStr()), ("skills", Arr(Ref("SkillCatalogSetting"))),
            ("egressNarrowing", Nullable(Arr(Ref("NetworkEgressRule")))),
            ("runLimits", Ref("CopilotRunLimitOverrides")), ("sourceControl", Nullable(Obj([],
                ("authMode", Enum("secret", "githubApp")), ("identityConnectionId", Str()),
                ("repository", Obj(["owner", "name"], ("owner", Str()), ("name", Str()))),
                ("apiSecretReference", Ref("SecretRef")), ("checkoutSecretReference", Ref("SecretRef")),
                ("webhookSecretReference", Ref("SecretRef")))))),
        ["ModelSelectionSettings"] = Obj(["reference"],
            ("reference", Str()), ("credentialReference", NullableRef("SecretRef")),
            ("sourceMode", new { type = new[] { "string", "null" }, @enum = new object?[] { "hostedCopilot", "byok", null } }),
            ("connectionId", new { type = new[] { "string", "null" }, format = "uuid" }),
            ("reasoningEffort", Nullable(Enum(ReasoningEffortValues))),
            ("modelBindingPin", NullableRef("RuntimeModelBindingPin"))),
        ["ModelCredentialIdentity"] = Obj(
            ["credentialSlotId", "scope", "providerId"],
            ("credentialSlotId", Uuid()),
            ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()),
            ("providerId", Str())),
        ["RuntimeRateCardPin"] = Obj(
            ["rateCardId", "rateCardVersion", "contentHash", "provenance"],
            ("rateCardId", Str()),
            ("rateCardVersion", Str()),
            ("contentHash", Str()),
            ("provenance", new
            {
                oneOf = new[]
                {
                    Ref("ManualRuntimeRateCardProvenance"),
                    Ref("AzureRetailRuntimeRateCardProvenance"),
                },
            })),
        ["PublicModelProviderBindingRevision"] = Obj(
            ["contractVersion", "providerId", "scope", "displayName", "providerType", "baseUrl",
                "deployment", "reasoningEfforts", "providerRevision", "configurationHash"],
            ("contractVersion", Int()),
            ("providerId", Str()),
            ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()),
            ("displayName", Str()),
            ("providerType", Str()),
            ("baseUrl", Str()),
            ("deployment", Str()),
            ("wireApi", NullableStr()),
            ("azureApiVersion", NullableStr()),
            ("reasoningEfforts", Arr(Str())),
            ("promptCapacityTokens", NullableInt()),
            ("providerRevision", Int()),
            ("rateCardId", NullableStr()),
            ("rateCardVersion", NullableStr()),
            ("configurationHash", Str()),
            ("credentialIdentity", NullableRef("ModelCredentialIdentity")),
            ("rateCardPin", NullableRef("RuntimeRateCardPin"))),
        ["PublicModelSelectionSettings"] = Obj(["reference"],
            ("reference", Str()),
            ("sourceMode", new { type = new[] { "string", "null" }, @enum = new object?[] { "hostedCopilot", "byok", null } }),
            ("connectionId", new { type = new[] { "string", "null" }, format = "uuid" }),
            ("reasoningEffort", Nullable(Enum(ReasoningEffortValues))),
            ("modelBindingPin", NullableRef("RuntimeModelBindingPin")),
            ("credentialIdentity", NullableRef("ModelCredentialIdentity")),
            ("providerBindingRevision", NullableRef("PublicModelProviderBindingRevision"))),
        ["PublicProjectConfiguration"] = Obj([],
            ("modelSelection", NullableRef("PublicModelSelectionSettings")),
            ("modelTaskOverrides", Arr(Ref("ModelTaskSelectionOverride"))),
            ("modelRoleOverrides", Arr(Ref("ModelRoleSelectionOverride"))),
            ("modelAgentOverrides", Arr(Ref("ModelAgentSelectionOverride"))),
            ("providerOverrides", Arr(Ref("ProjectProviderOverride"))),
            ("orderedProviderOverrides", Arr(Ref("ProjectOrderedProviderOverride"))),
            ("agentCharters", Arr(Ref("ProjectAgentCharter"))),
            ("casting", Arr(Ref("ProjectAgentCast"))),
            ("castingUniverse", NullableStr()),
            ("blueprintWorkflowReferences", Arr(Ref("BlueprintWorkflowReference"))),
            ("defaultWorkflowId", NullableStr()), ("skills", Arr(Ref("SkillCatalogSetting"))),
            ("egressNarrowing", Nullable(Arr(Ref("NetworkEgressRule")))),
            ("runLimits", Ref("CopilotRunLimitOverrides")), ("sourceControl", Nullable(Obj([],
                ("authMode", Enum("secret", "githubApp")), ("identityConnectionId", Str()),
                ("repository", Obj(["owner", "name"], ("owner", Str()), ("name", Str()))),
                ("apiSecretReference", Ref("SecretRef")), ("checkoutSecretReference", Ref("SecretRef")),
                ("webhookSecretReference", Ref("SecretRef")))))),
        ["RuntimeModelBindingPin"] = Obj(
            ["contractVersion", "modelSelectionReference", "modelId", "sourceMode",
               "configurationRevision", "configurationHash", "reasoningEffort"],
            ("contractVersion", Int()), ("modelSelectionReference", Str()), ("modelId", Str()),
            ("sourceMode", Enum("hostedCopilot", "byok")), ("configurationRevision", Str()),
            ("configurationHash", Str()), ("reasoningEffort", Enum(ReasoningEffortValues)),
            ("providerType", Nullable(Enum("azure", "openai", "anthropic")))),
        ["SecretRef"] = Obj(["id", "version"], ("id", Str()), ("version", Str())),
        ["SourceControlRepositoryPinRequest"] = Obj(["selectionCode"], ("selectionCode", Str())),
        ["SourceControlIssueRequest"] = Obj(["title"],
            ("title", Str()), ("body", NullableStr())),
        ["SourceControlIssue"] = Obj(["number", "title", "htmlUrl", "state"],
            ("number", Int()), ("title", Str()), ("htmlUrl", new { type = "string", format = "uri" }),
            ("state", Str())),
        ["SourceControlPullRequestRequest"] = Obj(
            ["title", "headBranch", "expectedHeadSha", "baseBranch", "expectedBaseSha", "draft"],
            ("title", Str()), ("body", NullableStr()), ("headBranch", Str()), ("expectedHeadSha", Str()),
            ("baseBranch", Str()), ("expectedBaseSha", Str()), ("draft", Bool())),
        ["SourceControlPullRequest"] = Obj(
            ["number", "htmlUrl", "state", "headBranch", "headSha", "baseBranch", "baseSha", "merged", "disposition"],
            ("number", Int()), ("htmlUrl", new { type = "string", format = "uri" }), ("state", Str()),
            ("headBranch", Str()), ("headSha", Str()), ("baseBranch", Str()), ("baseSha", Str()),
            ("merged", Bool()), ("disposition", Enum("created", "reused", "observed")),
            ("title", Str())),
        ["SourceControlReview"] = Obj(["id", "reviewer", "state"],
            ("id", Int()), ("reviewer", Str()),
            ("state", Enum("approved", "changesRequested", "commented", "pending", "dismissed", "unknown")),
            ("submittedAt", NullableDate())),
        ["SourceControlReviewList"] = Arr(Ref("SourceControlReview")),
        ["PrepareSourceControlWorkspaceRequest"] = Obj(["workspaceId", "baseSha", "branchName"],
            ("workspaceId", Str()), ("baseSha", Str()), ("branchName", Str())),
        ["PrepareSourceControlWorkspaceRevisionRequest"] = Obj(["baseSha", "branchName"],
            ("baseSha", Str()), ("branchName", Str())),
        ["SourceControlWorkspaceView"] = Obj(["workspaceId", "workspacePath", "baseSha", "branchName"],
            ("workspaceId", Str()), ("workspacePath", Str()), ("baseSha", Str()), ("branchName", Str())),
        ["SourceControlWorkspaceDiffView"] = Obj(["workspaceId", "baseSha", "headSha", "status", "patch"],
            ("workspaceId", Str()), ("baseSha", Str()), ("headSha", Str()), ("status", Str()), ("patch", Str())),
        ["PrepareSourceControlMergeIntentRequest"] = Obj(
            ["idempotencyKey", "expectedStateVersion", "workflowId", "definitionRevision", "workPlanId",
                "workflowStepId", "pullRequestNumber", "method"],
            ("idempotencyKey", Str()), ("expectedStateVersion", Int()), ("workflowId", Str()),
            ("definitionRevision", Str()), ("workPlanId", Str()), ("workflowStepId", Str()),
            ("pullRequestNumber", Int()), ("method", Enum("merge", "squash", "rebase"))),
        ["SourceControlRepositoryPinView"] = Obj(
            ["pinId", "repository", "providerId", "resourceId", "resourceGeneration", "providerRepositoryId",
                "defaultBranch", "isPrivate", "pinnedAt"],
            ("pinId", Str()), ("repository", Str()), ("providerId", Str()), ("resourceId", Str()),
            ("resourceGeneration", Int()), ("providerRepositoryId", Int()), ("defaultBranch", Str()),
            ("isPrivate", Bool()), ("pinnedAt", Date())),
        ["SourceControlMergeApprovalView"] = Obj(
            ["intentId", "approvalRequestId", "state", "decisionId", "stateVersion", "pendingGate"],
            ("intentId", Str()), ("approvalRequestId", Str()), ("state", Str()), ("decisionId", Uuid()),
            ("stateVersion", Int()), ("pendingGate", NullableRef("CoordinatorGateRequest"))),
        ["ExecutableActionGrantReference"] = Obj(["grantId", "revision"],
            ("grantId", Str()), ("revision", Str())),
        ["SourceControlMergeIntentView"] = Obj(
            ["intentId", "approvalRequestId", "state", "repository", "pullRequestNumber", "headBranch",
                "headSha", "baseBranch", "baseSha", "method"],
            ("intentId", Str()), ("approvalRequestId", Str()), ("state", Str()), ("repository", Str()),
            ("pullRequestNumber", Int()), ("headBranch", Str()), ("headSha", Str()), ("baseBranch", Str()),
            ("baseSha", Str()), ("method", Enum("merge", "squash", "rebase")),
            ("approvalDecisionId", NullableUuid()), ("approvalStateVersion", NullableInt()),
            ("mergeSha", NullableStr()), ("lastFailureCode", NullableStr()),
            ("grantReference", NullableRef("ExecutableActionGrantReference"))),
        ["SourceControlMergeExecutionView"] = Obj(["intentId", "state"],
            ("intentId", Str()), ("state", Str()), ("mergeSha", NullableStr()), ("failureCode", NullableStr())),
        ["SourceControlOutputCaptureSummary"] = Obj(
            ["captureId", "eventId", "eventPosition", "capturedAt", "workspaceId", "branchName", "baseSha",
                "outputTreeSha", "manifestSha256", "manifestByteLength", "patchSha256", "patchByteLength",
                "packageByteLength"],
            ("captureId", Str()), ("eventId", Uuid()), ("eventPosition", Int()), ("capturedAt", Date()),
            ("workspaceId", Str()), ("branchName", Str()), ("baseSha", Str()), ("outputTreeSha", Str()),
            ("manifestSha256", Str()), ("manifestByteLength", Int()), ("patchSha256", Str()),
            ("patchByteLength", Int()), ("packageByteLength", Int())),
        ["SourceControlOutputCapturePage"] = Obj(["captures"],
            ("captures", Arr(Ref("SourceControlOutputCaptureSummary"))),
            ("nextBeforeCapturedAt", NullableDate()), ("nextBeforeCaptureId", NullableStr())),
        ["SourceControlOutputFile"] = Obj(["path", "mode", "sha256", "byteLength"],
            ("path", Str()), ("mode", Str()), ("sha256", Str()), ("byteLength", Int())),
        ["SourceControlOutputManifest"] = Obj(
            ["contractVersion", "workspaceId", "runId", "repositoryId", "resourceGeneration",
                "workspaceIncarnationId", "branchName", "baseSha", "outputTreeSha", "files"],
            ("contractVersion", Int()), ("workspaceId", Str()), ("runId", Str()), ("repositoryId", Str()),
            ("resourceGeneration", Int()), ("workspaceIncarnationId", Uuid()), ("branchName", Str()),
            ("baseSha", Str()), ("outputTreeSha", Str()), ("files", Arr(Ref("SourceControlOutputFile")))),
        ["SourceControlOutputCaptureDetail"] = Obj(["capture", "manifest"],
            ("capture", Ref("SourceControlOutputCaptureSummary")),
            ("manifest", Ref("SourceControlOutputManifest"))),
        ["SourceControlOutputCaptureDiff"] = Obj(["capture", "patch"],
            ("capture", Ref("SourceControlOutputCaptureSummary")), ("patch", Str())),
        ["SourceControlOutputFileContent"] = new { type = "string", format = "binary" },
        ["ProjectProviderOverride"] = Obj(["seam", "providerId"],
            ("seam", ProviderSeamSchema()),
            ("providerId", Str())),
        ["ProjectOrderedProviderOverride"] = Obj(["seam", "providerIds"],
            ("seam", ProviderSeamSchema()),
            ("providerIds", Arr(Str()))),
        ["ProjectAgentCharter"] = Obj(["agentId", "name", "role", "charter"],
            ("agentId", Str()), ("name", Str()), ("role", Str()), ("charter", Str()),
            ("customRoleTitle", NullableStr())),
        ["ProjectAgentCast"] = Obj(["agentId", "role", "order"],
            ("agentId", Str()), ("role", Str()), ("order", Int())),
        ["ModelSelectionOverride"] = Obj([],
            ("reference", NullableStr()), ("reasoningEffort", Nullable(Enum(ReasoningEffortValues))),
            ("modelBindingPin", NullableRef("RuntimeModelBindingPin"))),
        ["ModelTaskSelectionOverride"] = Obj(["taskKind", "selection"],
            ("taskKind", Enum("planning", "review", "design", "security", "creativeWriting", "complex",
                "codeWriting", "straightforward")),
            ("selection", Ref("ModelSelectionOverride"))),
        ["ModelRoleSelectionOverride"] = Obj(["roleId", "selection"],
            ("roleId", Str()), ("selection", Ref("ModelSelectionOverride"))),
        ["ModelAgentSelectionOverride"] = Obj(["agentId", "selection"],
            ("agentId", Str()), ("selection", Ref("ModelSelectionOverride"))),
        ["BlueprintWorkflowReference"] = Obj(["blueprintId", "workflowId"],
            ("blueprintId", Str()), ("workflowId", Str())),
        ["SkillCatalogSetting"] = Obj(["skillId", "enabled", "order"],
            ("skillId", Str()), ("enabled", Bool()), ("order", Int()), ("revision", NullableInt()),
            ("contentDigest", NullableStr()), ("agentIds", Nullable(Arr(Str())))),
        ["CopilotRunLimitOverrides"] = Obj([],
            ("maxModelTurns", NullableInt()), ("maxToolCalls", NullableInt()), ("maxChildren", NullableInt()),
            ("maxConcurrentChildren", NullableInt()), ("maxWallTimeSeconds", NullableInt()),
            ("maxPromptTokens", NullableInt()),
            ("maxRevisionAttempts", Nullable(new { type = "integer", minimum = 0 })),
            ("copilotSoftCreditLimit", Nullable(new { type = "number", minimum = 0 })),
            ("copilotHardCreditLimit", Nullable(new { type = "number", minimum = 0 })),
            ("spendBudgets", Nullable(Arr(Ref("SpendBudget"))))),
        ["VersionedPlatformRuntimeDefaults"] = Obj(["revision", "defaults", "updatedByActorId", "createdAt"],
            ("revision", Int()), ("defaults", NullableRef("PlatformRuntimeDefaults")),
            ("updatedByActorId", NullableStr()), ("createdAt", NullableDate())),
        ["UpdatePlatformRuntimeDefaultsRequest"] = Obj(["expectedRevision", "defaults"],
            ("expectedRevision", Int()), ("defaults", Ref("PlatformRuntimeDefaults"))),
        // Native ACS policy artifacts carry file bytes and the SHA-256 of the content.
        ["NativeAcsArtifactFile"] = StrictObj(["relativePath", "bytes"],
            ("relativePath", Str()), ("bytes", Arr(ByteValue()))),
        ["NativeAcsArtifact"] = StrictObj(["manifestBytes", "files", "contentSha256"],
            ("manifestBytes", Arr(ByteValue())), ("files", Arr(Ref("NativeAcsArtifactFile"))),
            ("contentSha256", Str())),
        ["NativeAcsPolicyValidationRequest"] = StrictObj(["artifact"], ("artifact", Ref("NativeAcsArtifact"))),
        ["PlatformNativeAcsPolicyInstallPreflightRequest"] = StrictObj(
            ["policyId", "revision", "contentSha256", "sourceEpoch", "modelHosts"],
            ("policyId", Str()),
            ("revision", new { type = "integer", format = "int64", minimum = 1L }),
            ("contentSha256", Str()),
            ("sourceEpoch", new { type = "integer", format = "int64", minimum = 0L }),
            ("modelHosts", Arr(Str()))),
        ["PlatformNativeAcsPolicyInstallPreflightResponse"] = StrictObj(
            ["policyId", "revision", "contentSha256", "sourceEpoch", "governanceDecisionId",
             "governanceDecisionSequence", "governanceDecisionHash", "policyMode",
             "verifiedModelHosts"],
            ("policyId", Str()),
            ("revision", Int()),
            ("contentSha256", Str()),
            ("sourceEpoch", new { type = "integer", format = "int64", minimum = 0L }),
            ("governanceDecisionId", Uuid()),
            ("governanceDecisionSequence", Int()),
            ("governanceDecisionHash", Str()),
            ("policyMode", Str()),
            ("verifiedModelHosts", Arr(Str()))),
        ["NativeAcsProjectPolicyBaselineApprovalRequest"] = StrictObj(
            ["artifact", "idempotencyKey", "reason", "correlationId"],
            ("artifact", Ref("NativeAcsArtifact")),
            ("idempotencyKey", Str()),
            ("reason", Str()),
            ("correlationId", Str())),
        ["NativeAcsProjectPolicyBaselineRevokeRequest"] = StrictObj(
            ["reason", "correlationId"],
            ("reason", Str()),
            ("correlationId", Str())),
        ["NativeAcsProjectPolicyBaselineReceipt"] = Obj(
            ["baselineId", "installationId", "tenantId", "projectId", "policyId", "state", "contentSha256",
             "profileId", "approverIssuer", "approverActorId", "approvedAt", "replayed"],
            ("baselineId", Str()),
            ("installationId", Str()),
            ("tenantId", Str()),
            ("projectId", Str()),
            ("policyId", Str()),
            ("state", Str()),
            ("contentSha256", Str()),
            ("profileId", Str()),
            ("approverIssuer", Str()),
            ("approverActorId", Str()),
            ("approvedAt", Str()),
            ("operatorIssuer", NullableStr()),
            ("operatorActorId", NullableStr()),
            ("platformPolicyId", NullableStr()),
            ("platformPolicyRevision", NullableInt()),
            ("platformContentSha256", NullableStr()),
            ("pinnedAt", NullableStr()),
            ("revokedByIssuer", NullableStr()),
            ("revokedByActorId", NullableStr()),
            ("revokedAt", NullableStr()),
            ("replayed", Bool())),
        ["NativeAcsPolicyWriteRequest"] = StrictObj(
            ["expectedRevision", "artifact", "idempotencyKey", "reason", "correlationId"],
            ("expectedRevision", NullableInt()), ("artifact", Ref("NativeAcsArtifact")),
            ("idempotencyKey", Str()), ("reason", Str()), ("correlationId", Str())),
        ["NativeAcsPolicyProviderHostRequestBinding"] = StrictObj(
            ["requestId", "providerId", "providerRevision", "host", "port"],
            ("requestId", Uuid()),
            ("providerId", Str()),
            ("providerRevision", new { type = "integer", format = "int64", minimum = 1L }),
            ("host", Str()),
            ("port", new { type = "integer", minimum = 1, maximum = 65535 })),
        ["PlatformNativeAcsPolicyWriteRequest"] = StrictObj(
            ["expectedRevision", "artifact", "idempotencyKey", "reason", "correlationId"],
            ("expectedRevision", NullableInt()),
            ("artifact", Ref("NativeAcsArtifact")),
            ("idempotencyKey", Str()),
            ("reason", Str()),
            ("correlationId", Str()),
            ("providerHostRequest", Nullable(Ref("NativeAcsPolicyProviderHostRequestBinding"))),
            ("preparationId", NullableUuid())),
        ["NativeAcsDiagnostic"] = Obj(["code", "message"],
            ("code", Str()), ("message", Str()), ("relativePath", NullableStr()),
            ("line", NullableInt()), ("column", NullableInt())),
        ["NativeAcsPolicyValidationResponse"] = Obj(["isValid", "diagnostics"],
            ("isValid", Bool()), ("diagnostics", Arr(Ref("NativeAcsDiagnostic")))),
        ["NativeAcsPolicyScopeType"] = Enum("platform", "project"),
        ["NativeAcsPolicyReadResult"] = Obj(
            ["scopeType", "scopeId", "policyId", "revision", "contentSha256", "artifact", "updatedAt"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")), ("scopeId", Str()), ("policyId", Str()),
            ("revision", Int()), ("contentSha256", Str()), ("artifact", Ref("NativeAcsArtifact")),
            ("updatedAt", Date())),
        ["NativeAcsPolicyRevisionSummary"] = StrictObj(
            ["revision", "contentSha256", "createdAt"],
            ("revision", Int()), ("contentSha256", Str()), ("createdAt", Date())),
        ["NativeAcsPolicyRevisionPage"] = StrictObj(
            ["scopeType", "scopeId", "policyId", "snapshotRevision", "items", "nextCursor"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")), ("scopeId", Str()), ("policyId", NullableStr()),
            ("snapshotRevision", NullableInt()), ("items", Arr(Ref("NativeAcsPolicyRevisionSummary"))),
            ("nextCursor", NullableStr())),
        ["NativeAcsPolicyRevisionReadResult"] = StrictObj(
            ["scopeType", "scopeId", "policyId", "revision", "contentSha256", "artifact", "createdAt"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")), ("scopeId", Str()), ("policyId", Str()),
            ("revision", Int()), ("contentSha256", Str()), ("artifact", Ref("NativeAcsArtifact")),
            ("createdAt", Date())),
        ["NativeAcsPolicyScopeSummary"] = StrictObj(
            ["scopeType", "scopeId", "policyId", "revision", "contentSha256", "updatedAt"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")), ("scopeId", Str()), ("policyId", Str()),
            ("revision", Int()), ("contentSha256", Str()), ("updatedAt", Date())),
        ["NativeAcsPolicyScopePage"] = StrictObj(
            ["items", "nextCursor"],
            ("items", Arr(Ref("NativeAcsPolicyScopeSummary"))), ("nextCursor", NullableStr())),
        ["GovernanceDecisionRoleRevision"] = StrictObj(
            ["assignmentId", "revision"],
            ("assignmentId", Uuid()),
            ("revision", new { type = "integer", format = "int64", minimum = 1 })),
        ["GovernanceDecisionDetail"] = StrictObj(
            ["decisionType", "outcome", "approvalState", "effectiveRoleRevisions", "correlationId", "decidedAt"],
            ("decisionType", Str()),
            ("outcome", Enum("allow", "deny", "approve", "reject", "pending")),
            ("approvalState", Enum("notRequired", "pending", "approved", "rejected")),
            ("policyRevision", Nullable(new { type = "integer", format = "int64", minimum = 1 })),
            ("policyArtifactSha256", Nullable(new { type = "string", pattern = "^[0-9a-f]{64}$" })),
            ("selectedRule", NullableStr()),
            ("interventionPoint", NullableStr()),
            ("requestId", NullableStr()),
            ("actionId", NullableStr()),
            ("runId", NullableStr()),
            ("agentId", NullableStr()),
            ("roleId", NullableStr()),
            ("humanEntraOid", NullableUuid()),
            ("tenantId", NullableUuid()),
            ("brokerIssuer", NullableStr()),
            ("brokerSubject", NullableStr()),
            ("effectiveRoleRevisions", Arr(Ref("GovernanceDecisionRoleRevision"))),
            ("ownerReceiptId", NullableStr()),
            ("ownerReceiptPosition", Nullable(new { type = "integer", format = "int64", minimum = 1 })),
            ("compilerGeneration", NullableStr()),
            ("applicationGeneration", NullableStr()),
            ("correlationId", Str()),
            ("decidedAt", Date())),
        ["GovernanceDecisionHistoryItem"] = StrictObj(
            ["decisionId", "sequence", "previousHash", "recordHash", "recordedAt", "decision"],
            ("decisionId", Uuid()),
            ("sequence", new { type = "integer", format = "int64", minimum = 1 }),
            ("previousHash", new { type = "string", pattern = "^[0-9a-f]{64}$" }),
            ("recordHash", new { type = "string", pattern = "^[0-9a-f]{64}$" }),
            ("recordedAt", Date()),
            ("decision", Ref("GovernanceDecisionDetail"))),
        ["GovernanceDecisionHistoryPage"] = StrictObj(
            ["scopeType", "scopeId", "resourceType", "resourceId", "items", "nextBeforeSequence"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")),
            ("scopeId", Str()),
            ("resourceType", Str()),
            ("resourceId", Str()),
            ("items", Arr(Ref("GovernanceDecisionHistoryItem"))),
            ("nextBeforeSequence", Nullable(new { type = "integer", format = "int64", minimum = 1 }))),
        ["NativeAcsPolicyWriteReceipt"] = Obj(
            ["scopeType", "scopeId", "policyId", "revision", "contentSha256", "auditId", "outboxId", "replayed"],
            ("scopeType", Ref("NativeAcsPolicyScopeType")), ("scopeId", Str()), ("policyId", Str()),
            ("revision", Int()), ("contentSha256", Str()), ("auditId", Uuid()), ("outboxId", Uuid()),
            ("replayed", Bool())),
        ["NativeAcsPolicyPreparationReceipt"] = StrictObj(
            ["preparationId", "scopeType", "scopeId", "policyId", "expectedHeadPolicyId",
                "expectedHeadRevision", "expectedHeadContentSha256", "proposedContentSha256", "state",
                "checkpoint", "createdAt", "replayed"],
            ("preparationId", Uuid()),
            ("scopeType", Enum("platform")),
            ("scopeId", Str()),
            ("policyId", Str()),
            ("expectedHeadPolicyId", NullableStr()),
            ("expectedHeadRevision", NullableInt()),
            ("expectedHeadContentSha256", Nullable(new { type = "string", pattern = "^[0-9a-f]{64}$" })),
            ("proposedContentSha256", new { type = "string", pattern = "^[0-9a-f]{64}$" }),
            ("state", Enum("pending")),
            ("checkpoint", NullableStr()),
            ("createdAt", Date()),
            ("replayed", Bool()),
            ("governanceDecisionId", NullableUuid()),
            ("governanceDecisionHash", Nullable(new { type = "string", pattern = "^[0-9a-f]{64}$" }))),
        ["NativeAcsPolicyPreparationResponse"] = new
        {
            oneOf = new[]
            {
                Ref("NativeAcsPolicyPreparationReceipt"),
                Ref("NativeAcsPolicyWriteReceipt"),
            },
        },
        ["ModelProviderRemovalRequest"] = StrictObj(
            ["operationId", "expectedRevision"],
            ("operationId", Uuid()),
            ("expectedRevision", new
            {
                type = "integer",
                format = "int64",
                minimum = 1L,
                maximum = long.MaxValue - 1,
            })),
        ["ModelProviderRemovalResponse"] = StrictObj(
            ["operationId", "status"],
            ("operationId", Uuid()),
            ("status", Enum("pending"))),
        ["ModelProviderDraftSaveRequest"] = WithRateCardPair(StrictObj(
            ["operationId", "expectedRevision", "name", "type", "base_url", "model"],
            ("operationId", Uuid()), ("expectedRevision", new { type = "integer", format = "int64",
                minimum = 1L, maximum = long.MaxValue - 1 }), ("name", Str()),
            ("type", Enum("openai", "azure", "anthropic")), ("base_url", Str()), ("model", Str()),
            ("wire_api", Nullable(Enum("completions", "responses"))),
            ("azure_api_version", NullableStr()),
            ("reasoning_efforts", BoundedArray(
                Enum("none", "minimal", "low", "medium", "high", "xhigh"), 0, 6)),
            ("prompt_capacity_tokens", NullableInt()),
            ("rate_card_id", NullableStr()), ("rate_card_version", NullableStr()))),
        ["ModelProviderCredentialPutRequest"] = StrictObj(
            ["operationId", "expectedProviderRevision"],
            ("operationId", Uuid()),
            ("expectedProviderRevision", new { type = "integer", format = "int64", minimum = 1L, maximum = long.MaxValue - 1 }),
            ("expectedCredentialRevision", new { type = "integer", format = "int64", minimum = 0L, maximum = long.MaxValue - 1 }),
            ("apiKey", NullableStr()),
            ("recoverySecretVersion", NullableStr()),
            ("recheckExistingVersion", Nullable(Bool()))),
        ["ModelProviderCredentialDeleteRequest"] = StrictObj(
            ["operationId"],
            ("operationId", Uuid()),
            ("expectedProviderRevision", Nullable(new { type = "integer", format = "int64", minimum = 1L, maximum = long.MaxValue - 1 })),
            ("expectedCredentialRevision", Nullable(new { type = "integer", format = "int64", minimum = 1L, maximum = long.MaxValue - 1 })),
            ("cancel", Nullable(Bool()))),
        ["ModelProviderCredentialOperationResponse"] = StrictObj(
            ["operationId", "status", "scope", "providerId"],
            ("operationId", Uuid()),
            ("status", Enum("published", "quarantined", "publication_pending", "cancelled", "disabled")),
            ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()),
            ("providerId", Str()),
            ("providerRevision", Nullable(new { type = "integer", format = "int64" })),
            ("credentialRevision", Nullable(new { type = "integer", format = "int64" })),
            ("credentialVersion", NullableStr()),
            ("configurationHash", NullableStr()),
            ("providerState", Nullable(Enum("Draft", "Available")))),
        ["ModelProviderCredentialOperationStatusResponse"] = StrictObj(
            ["operationId", "scope", "projectId", "providerId", "status"],
            ("operationId", Uuid()),
            ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()),
            ("providerId", Str()),
            ("status", Enum("pending", "publication_pending", "published", "quarantined", "cancelled", "disable_pending", "disabled")),
            ("providerRevision", Nullable(new { type = "integer", format = "int64" })),
            ("hasCredential", Nullable(Bool()))),
        ["ModelProviderCredentialStatusResponse"] = StrictObj(
            ["scope", "projectId", "providerId", "providerRevision", "state", "credentialRevision"],
            ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()),
            ("providerId", Str()),
            ("providerRevision", new { type = "integer", format = "int64", minimum = 1L }),
            ("state", Enum("not_set", "enabled", "disabled", "pending", "quarantined")),
            ("credentialRevision", new { type = "integer", format = "int64", minimum = 0L })),
        ["ModelProviderDraftPlatformCreateRequest"] = WithRateCardPair(WithReferencePin(StrictObj(
            ["operationId", "expectedRevision", "name", "type", "base_url", "model"],
            ("operationId", Uuid()), ("expectedRevision", new { type = "integer", format = "int64", @const = 0 }),
            ("name", Str()),
            ("type", Enum("openai", "azure", "anthropic")), ("base_url", Str()), ("model", Str()),
            ("wire_api", Nullable(Enum("completions", "responses"))),
            ("azure_api_version", NullableStr()),
            ("reasoning_efforts", BoundedArray(
                Enum("none", "minimal", "low", "medium", "high", "xhigh"), 0, 6)),
            ("prompt_capacity_tokens", NullableInt()),
            ("rate_card_id", NullableStr()), ("rate_card_version", NullableStr()),
            ("reference", new { type = "string", minLength = 1, maxLength = 256,
                pattern = "^(?!.*__)[A-Za-z0-9.-](?:[A-Za-z0-9._-]{0,254}[A-Za-z0-9.-])?(?![\\s\\S])" }),
            ("targetInstallationId", new { type = "string", format = "uuid",
                pattern = "^(?!00000000-0000-0000-0000-000000000000(?![\\s\\S]))[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![\\s\\S])" })))),
        ["ModelProviderDraftProjectCreateRequest"] = WithRateCardPair(StrictObj(
            ["operationId", "expectedRevision", "name", "type", "base_url", "model"],
            ("operationId", Uuid()), ("expectedRevision", new { type = "integer", format = "int64", @const = 0 }),
            ("name", Str()), ("type", Enum("openai", "azure", "anthropic")),
            ("base_url", Str()), ("model", Str()),
            ("wire_api", Nullable(Enum("completions", "responses"))),
            ("azure_api_version", NullableStr()),
            ("reasoning_efforts", BoundedArray(
                Enum("none", "minimal", "low", "medium", "high", "xhigh"), 0, 6)),
            ("prompt_capacity_tokens", NullableInt()),
            ("rate_card_id", NullableStr()), ("rate_card_version", NullableStr()))),
        ["ModelProviderDraft"] = StrictObj(
            ["id", "name", "type", "base_url", "model", "wire_api", "azure_api_version",
                "reasoning_efforts", "prompt_capacity_tokens", "scope", "projectId", "state",
                "revision", "configurationHash", "rate_card_id", "rate_card_version",
                "has_api_key", "is_active", "hasCredential"],
            ("id", Str()), ("name", Str()), ("type", Enum("openai", "azure", "anthropic")),
            ("base_url", Str()), ("model", Str()), ("wire_api", Nullable(Enum("completions", "responses"))),
            ("azure_api_version", NullableStr()), ("reasoning_efforts", Arr(Enum("none", "minimal", "low", "medium", "high", "xhigh"))),
            ("prompt_capacity_tokens", NullableInt()), ("scope", Enum("platform", "project")),
            ("projectId", NullableStr()), ("state", Enum("Draft", "Available")), ("revision", Int()),
            ("configurationHash", Str()), ("has_api_key", Bool()), ("is_active", Bool()),
            ("hasCredential", Bool()), ("reference", Str()),
            ("rate_card_id", NullableStr()), ("rate_card_version", NullableStr()),
            ("egress", Nullable(Ref("ModelProviderEgressStatus")))),
        ["ModelProviderEgressStatus"] = StrictObj(
            ["host", "port", "destinationState", "canApprove", "deliveryStatus"],
            ("host", Str()), ("port", Int()),
            ("destinationState", Nullable(Enum("requested"))),
            ("canApprove", Bool()),
            ("deliveryStatus", Enum("pending", "delivered", "failed", "unavailable")),
            ("requestId", NullableUuid()),
            ("approvalStatus", Nullable(Enum("pending", "accepted", "enforced", "failed", "unavailable"))),
            ("preparationId", NullableUuid()),
            ("policyRevision", NullableInt())),
        ["PlatformEgressDestination"] = StrictObj(
            ["destinationId", "requestId", "host", "port", "state", "origin", "scope",
                "projectId", "tenantId", "providerId", "providerRevision", "requestedBy", "requestedAt"],
            ("destinationId", Uuid()), ("requestId", Uuid()),
            ("host", Str()), ("port", Int()),
            ("state", Enum("requested")),
            ("origin", Enum("modelProvider")),
            ("scope", Enum("platform", "project")), ("projectId", NullableStr()),
            ("tenantId", Str()), ("providerId", Str()), ("providerRevision", Int()),
            ("requestedBy", Str()), ("requestedAt", Date()),
            ("approvalStatus", Nullable(Enum("pending", "accepted", "enforced", "failed", "unavailable"))),
            ("preparationId", NullableUuid()),
            ("policyRevision", NullableInt())),
        ["PlatformEgressDestinationPage"] = StrictObj(
            ["destinations", "nextCursor"],
            ("destinations", Arr(Ref("PlatformEgressDestination"))), ("nextCursor", NullableStr())),
        ["ModelProviderDraftPage"] = Obj(
            ["switchMode", "activeProviderId", "settingsRevision", "providers", "nextAfterProviderId"],
            ("switchMode", Nullable(Enum("untouched", "active", "explicitHosted"))),
            ("activeProviderId", NullableStr()), ("settingsRevision", NullableInt()),
            ("activeProviderRevision", NullableInt()),
            ("providers", Arr(Ref("ModelProviderDraft"))), ("nextAfterProviderId", NullableStr())),
        ["ActivatePlatformModelProviderRequest"] = StrictObj(
            ["expectedSettingsRevision", "expectedProviderRevision"],
            ("expectedSettingsRevision", Int()), ("expectedProviderRevision", Int())),
        ["DeactivatePlatformModelProviderRequest"] = StrictObj(
            ["expectedSettingsRevision"],
            ("expectedSettingsRevision", Int())),
        ["PlatformModelDefaultSwitchResult"] = StrictObj(
            ["mode", "activeProviderId", "settingsRevision"],
            ("mode", Enum("untouched", "active", "explicitHosted")), ("activeProviderId", NullableStr()),
            ("settingsRevision", Int())),
        ["ByokDeploymentBindingSnapshot"] = Obj(
            ["revision", "bindings"],
            ("revision", Str()), ("bindings", Arr(Ref("ByokDeploymentBinding")))),
        ["ByokDeploymentBinding"] = Obj(
            ["reference", "enabled", "reasoningEfforts"],
            ("reference", Str()), ("enabled", Bool()), ("reasoningEfforts", Arr(Str()))),
        ["ModelProviderDraftError"] = Obj(
            ["code"], ("code", Str()), ("id", NullableStr()), ("revision", NullableInt())),
        // Platform component report: identities, versions, and readiness only; no options or endpoints.
        ["PlatformComponentReport"] = Obj(["observedAt", "areas"],
            ("observedAt", Date()), ("areas", Arr(Ref("PlatformComponentAreaReport")))),
        ["PlatformComponentAreaReport"] = Obj(
            ["area", "purpose", "owner", "cardinality", "readiness", "reason", "active", "available"],
            ("area", Enum("sessions", "snapshots", "sandbox", "storage", "memory", "policy", "guardrails",
                "networkPolicy", "cost", "applicationHosting", "canvas", "secrets", "sourceControl",
                "telemetry", "messaging", "objectStore")),
            ("purpose", Str()),
            ("owner", Enum("eventsAndSessions", "environment", "knowledge", "orchestrator", "identityBroker", "none")),
            ("cardinality", Enum("exclusive", "orderedComposite", "platformSingleton", "layered",
                "keyedByMeterSource", "perApplication", "perCanvas")),
            ("readiness", Ref("PlatformComponentReadiness")), ("reason", NullableStr()),
            ("active", Arr(Ref("PlatformComponentActiveImplementation"))),
            ("available", Arr(Ref("PlatformComponentAvailableImplementation")))),
        ["PlatformComponentReadiness"] = Enum("ready", "degraded", "notReady", "disabled", "notAvailable", "unknown"),
        ["PlatformComponentActiveImplementation"] = Obj(
            ["implementationId", "displayName", "version", "hosting", "layer", "meterSource", "order", "readiness", "reason", "observedAt"],
            ("implementationId", Str()), ("displayName", Str()), ("version", Str()), ("hosting", Str()),
            ("layer", NullableStr()), ("meterSource", NullableStr()), ("order", NullableInt()),
            ("readiness", Ref("PlatformComponentReadiness")), ("reason", NullableStr()), ("observedAt", Date())),
        ["PlatformComponentAvailableImplementation"] = Obj(
            ["implementationId", "displayName", "version", "enabled"],
            ("implementationId", Str()), ("displayName", Str()), ("version", Str()), ("enabled", Bool())),
        ["PlatformRuntimeDefaults"] = Obj(["egressBaseline", "runLimits"],
            ("modelSelection", NullableRef("ModelSelectionSettings")),
            ("modelDefaultSwitch", Ref("PlatformModelDefaultSwitch")),
            ("modelTaskDefaults", Arr(Ref("ModelTaskSelectionOverride"))),
            ("modelRoleDefaults", Arr(Ref("ModelRoleSelectionOverride"))),
            ("modelAgentDefaults", Arr(Ref("ModelAgentSelectionOverride"))),
            ("egressBaseline", Arr(Ref("NetworkEgressRule"))), ("runLimits", Ref("CopilotRunLimits"))),
        ["PlatformModelDefaultSwitch"] = Obj(
            ["mode", "managedTaskKinds"],
            ("mode", Enum("untouched", "active", "explicitHosted")),
            ("activeProviderId", NullableStr()), ("providerRevision", NullableInt()),
            ("managedTaskKinds", Arr(Enum("planning", "review", "design", "security", "creativeWriting",
                "complex", "codeWriting", "straightforward")))),
        ["CopilotRunLimits"] = Obj(["maxModelTurns", "maxToolCalls", "maxChildren", "maxConcurrentChildren", "maxWallTimeSeconds", "maxPromptTokens"],
            ("maxModelTurns", Int()), ("maxToolCalls", Int()), ("maxChildren", Int()),
            ("maxConcurrentChildren", Int()), ("maxWallTimeSeconds", Int()), ("maxPromptTokens", Int()),
            ("maxRevisionAttempts", Nullable(new { type = "integer", minimum = 0 })),
            ("copilotSoftCreditLimit", Nullable(new { type = "number", minimum = 0 })),
            ("copilotHardCreditLimit", Nullable(new { type = "number", minimum = 0 })),
            ("spendBudgets", Nullable(Arr(Ref("SpendBudget"))))),
        ["SpendBudget"] = Obj(
            ["budgetId", "revision", "scope", "meterSource", "unit", "softLimit", "hardLimit", "reservePerDispatch"],
            ("budgetId", Str()), ("revision", Int()), ("scope", Enum("project", "run", "agent")),
            ("meterSource", Str()), ("unit", Str()), ("softLimit", Nullable(Number())),
            ("hardLimit", Nullable(Number())), ("reservePerDispatch", Number()),
            ("agentId", NullableStr()), ("period", NullableRef("UsageSpendPeriod"))),
        ["UsageSpendPeriod"] = Obj(["periodId", "startsAt", "endsAt"],
            ("periodId", Str()), ("startsAt", Date()), ("endsAt", Date())),
        ["NetworkEgressRule"] = Obj(["purpose", "destinationKind", "destination", "port", "protocol"],
            ("purpose", Enum("dnsResolver", "controlPlane", "modelEndpoint", "sourceControl", "packageRegistry", "remoteMcp", "publicHttps")),
            ("destinationKind", Enum("fqdn", "cidr", "kubernetesService")), ("destination", Str()),
            ("port", Int()), ("protocol", Enum("tcp", "udp"))),
        ["AcceptRunSelectionRequest"] = Obj(["expectedProjectConfigRevision", "expectedPlatformRuntimeRevision", "context"],
            ("expectedProjectConfigRevision", Int()), ("expectedPlatformRuntimeRevision", Int()),
            ("context", Ref("RunSelectionContext"))),
        ["RunSelectionContext"] = Obj(["revision", "availableModelSelectionReferences", "providerRequirements", "requiredEgress"],
            ("revision", Str()), ("availableModelSelectionReferences", Arr(Str())),
            ("providerRequirements", Arr(Ref("ProviderRequirement"))), ("requiredEgress", Arr(Ref("NetworkEgressRule")))),
        ["ProviderRequirement"] = Obj(["seam", "requiredAdapterVersion", "requiredOptionsSchemaVersion", "requiredCapabilities", "requiredL3L4Capabilities", "requiredL7Capabilities"],
            ("seam", ProviderSeamSchema()),
            ("meterSource", NullableStr()), ("requiredAdapterVersion", Str()), ("requiredOptionsSchemaVersion", Int()),
            ("requiredCapabilities", Arr(Str())), ("requiredL3L4Capabilities", Arr(Str())), ("requiredL7Capabilities", Arr(Str()))),
        ["EffectiveRunSelection"] = Obj(["projectId", "runId", "projectRevision", "projectConfigurationRevision", "platformRuntimeRevision", "contextRevision", "modelSelection", "providers", "egressAllowlist", "runLimits", "projectConfiguration", "egressBaseline", "requiredEgress", "modelSelections", "modelTaskSelections"],
            ("projectId", Str()), ("runId", Str()), ("projectRevision", Int()), ("projectConfigurationRevision", Int()),
            ("platformRuntimeRevision", Int()), ("contextRevision", Str()), ("modelSelection", Ref("PublicModelSelectionSettings")),
            ("providers", Arr(Ref("EffectiveProviderSelection"))), ("egressAllowlist", Arr(Ref("NetworkEgressRule"))),
            ("runLimits", Ref("CopilotRunLimits")), ("projectConfiguration", Ref("PublicProjectConfiguration")),
            ("egressBaseline", Arr(Ref("NetworkEgressRule"))),
            ("projectEgressNarrowing", Nullable(Arr(Ref("NetworkEgressRule")))),
            ("requiredEgress", Arr(Ref("NetworkEgressRule"))),
            ("modelSelections", Arr(Ref("PublicEffectiveModelSelection"))),
            ("modelTaskSelections", Arr(Ref("ModelTaskSelectionReference")))),
        ["PublicEffectiveModelSelection"] = Obj(["selection", "connectionScope"],
            ("selection", Ref("PublicModelSelectionSettings")),
            ("connectionScope", Enum("project", "platform"))),
        ["ModelTaskSelectionReference"] = Obj(["taskKind", "modelSelectionReference", "reasoningEffort"],
            ("taskKind", Enum("planning", "review", "design", "security", "creativeWriting", "complex",
                "codeWriting", "straightforward")),
            ("roleId", NullableStr()), ("agentId", NullableStr()),
            ("modelSelectionReference", Str()),
            ("reasoningEffort", Enum(ReasoningEffortValues))),
        ["EffectiveProviderSelection"] = Obj(["cardinality", "seam", "candidates"],
            ("cardinality", Enum("exclusive", "orderedComposite", "platformSingleton", "layered", "keyedByMeterSource", "perApplication")),
            ("seam", ProviderSeamSchema()), ("candidates", Arr(Ref("EffectiveProviderCandidate"))), ("meterSource", NullableStr())),
        ["EffectiveProviderCandidate"] = Obj(["seam", "providerId", "adapterVersion", "optionsSchemaVersion", "optionsRevision", "hosting", "advertisedCapabilities", "requiredCapabilities"],
            ("seam", ProviderSeamSchema()), ("providerId", Str()), ("adapterVersion", Str()),
            ("optionsSchemaVersion", Int()), ("optionsRevision", Str()),
            ("hosting", Enum("inProcess", "sidecar", "remoteService", "kubernetesController", "managedRuntime")),
            ("advertisedCapabilities", Arr(Str())), ("requiredCapabilities", Arr(Str())),
            ("layer", Nullable(Enum("l3L4", "l7")))),

        ["ProjectRunStartedBy"] = StrictObj(["issuer", "subject"], ("issuer", Str()), ("subject", Str())),
        ["ProjectRunSummary"] = StrictObj(
            ["runId", "rootSessionId", "title", "goal", "workflowId", "state", "needsInputCount",
                "createdAt", "updatedAt", "completedAt", "startedBy"],
            ("runId", Str()), ("rootSessionId", NullableStr()), ("title", NullableStr()), ("goal", NullableStr()),
            ("workflowId", NullableStr()),
            ("state", Enum("idle", "active", "blocked", "completed", "failed", "indeterminate", "cancelled")),
            ("needsInputCount", Int()),
            ("createdAt", Date()), ("updatedAt", Date()), ("completedAt", Nullable(Date())),
            ("startedBy", Ref("ProjectRunStartedBy"))),
        ["ProjectRunPage"] = StrictObj(["projectId", "items", "nextCursor"],
            ("projectId", Str()), ("items", Arr(Ref("ProjectRunSummary"))), ("nextCursor", NullableStr())),
        ["RunEgressRecord"] = StrictObj(
            ["host", "address", "port", "verdict", "firstSeen", "lastSeen", "count"],
            ("host", NullableStr()),
            ("address", NullableStr()),
            ("port", Int()),
            ("verdict", Enum("allowed", "denied")),
            ("firstSeen", Date()),
            ("lastSeen", Date()),
            ("count", new { type = "integer", format = "int64" })),
        ["RunEgressPage"] = StrictObj(
            ["runId", "coverage", "delayedUntil", "items", "nextCursor"],
            ("runId", Str()),
            ("coverage", Enum("Unavailable")),
            ("delayedUntil", Nullable(Date())),
            ("items", Arr(Ref("RunEgressRecord"))),
            ("nextCursor", NullableStr())),
        ["ProjectSourceControlRepository"] = StrictObj(["owner", "name"], ("owner", Str()), ("name", Str())),
        ["ProjectIssueSummary"] = StrictObj(
            ["taskId", "taskState", "providerId", "repository", "number", "title", "state", "createdAt", "updatedAt"],
            ("taskId", Str()), ("taskState", Enum("backlog", "ready", "claimed")), ("providerId", Str()),
            ("repository", Ref("ProjectSourceControlRepository")), ("number", Int()), ("title", Str()),
            ("state", Enum("open", "closed")), ("createdAt", Date()), ("updatedAt", Date())),
        ["ProjectIssuePage"] = StrictObj(["projectId", "items", "nextCursor"],
            ("projectId", Str()), ("items", Arr(Ref("ProjectIssueSummary"))), ("nextCursor", NullableStr())),
        ["ProjectPullRequestSummary"] = StrictObj(
            ["providerId", "repository", "number", "title", "htmlUrl", "state", "headBranch", "headSha",
             "baseBranch", "baseSha", "runId", "disposition", "recordedAt", "updatedAt"],
            ("providerId", Str()), ("repository", Ref("ProjectSourceControlRepository")), ("number", Int()),
            ("title", NullableStr()), ("htmlUrl", Str()), ("state", Enum("open", "closed", "merged")),
            ("headBranch", Str()), ("headSha", Str()), ("baseBranch", Str()), ("baseSha", Str()),
            ("runId", Str()), ("disposition", Enum("created", "reused")),
            ("recordedAt", Date()), ("updatedAt", Date())),
        ["ProjectPullRequestCoverage"] = StrictObj(["recordedSince", "includesEarlierPullRequests"],
            ("recordedSince", Date()), ("includesEarlierPullRequests", Bool())),
        ["ProjectPullRequestPage"] = StrictObj(["projectId", "coverage", "items", "nextCursor"],
            ("projectId", Str()), ("coverage", Ref("ProjectPullRequestCoverage")),
            ("items", Arr(Ref("ProjectPullRequestSummary"))), ("nextCursor", NullableStr())),
        // Strict reporting schemas preserve nullable measurements and independent cost units.
        ["ProjectMetricsDay"] = StrictObj(["date", "created", "completed"],
            ("date", new { type = "string", format = "date" }), ("created", Int()), ("completed", Int())),
        ["ProjectMetrics"] = StrictObj(
            ["projectId", "from", "to", "activeRuns", "blockedRuns", "runsInRange", "runsTotal",
                "completedRuns", "succeededRuns", "sessionHistoryRecordsTotal", "series"],
            ("projectId", Str()), ("from", Date()), ("to", Date()),
            ("activeRuns", Int()), ("blockedRuns", Int()), ("runsInRange", Int()), ("runsTotal", Int()),
            ("completedRuns", Int()), ("succeededRuns", Int()),
            ("sessionHistoryRecordsTotal", NullableInt()), ("series", Arr(Ref("ProjectMetricsDay")))),
        ["ProjectUsageCost"] = StrictObj(["priceUnit", "disposition", "amount"],
            ("priceUnit", NullableStr()), ("disposition", Enum("estimate", "reconciled", "unpriced")),
            ("amount", NullableNumber())),
        ["ProjectUsageItem"] = StrictObj(
            ["id", "requestCount", "inputTokens", "outputTokens", "cachedTokens", "cacheWriteTokens",
                "reasoningTokens", "avgDurationMs", "runs", "unpricedRequestCount", "cost"],
            ("id", Str()), ("requestCount", NullableInt()), ("inputTokens", NullableNumber()),
            ("outputTokens", NullableNumber()), ("cachedTokens", NullableNumber()),
            ("cacheWriteTokens", NullableNumber()), ("reasoningTokens", NullableNumber()),
            ("avgDurationMs", NullableNumber()), ("runs", Int()), ("unpricedRequestCount", NullableInt()),
            ("cost", Arr(Ref("ProjectUsageCost")))),
        ["ProjectUsage"] = StrictObj(["projectId", "from", "to", "usageByModel", "usageByAgent"],
            ("projectId", Str()), ("from", Date()), ("to", Date()),
            ("usageByModel", Arr(Ref("ProjectUsageItem"))), ("usageByAgent", Arr(Ref("ProjectUsageItem")))),
        ["AzureRetailMeterCandidate"] = StrictObj(
            ["meterId", "meterName", "productName", "skuName", "unitOfMeasure", "currencyCode",
                "retailPrice", "tierMinimumUnits", "usdPer1M"],
            ("meterId", Str()), ("meterName", Str()), ("productName", Str()), ("skuName", Str()),
            ("unitOfMeasure", Str()), ("currencyCode", Str()), ("retailPrice", NullableNumber()),
            ("tierMinimumUnits", NullableNumber()), ("usdPer1M", NullableNumber())),
        ["AzureRetailPriceLookupResult"] = StrictObj(
            ["region", "sourceUrl", "retrievedOn", "items"],
            ("region", Str()), ("sourceUrl", new { type = "string", format = "uri" }),
            ("retrievedOn", Date()), ("items", Arr(Ref("AzureRetailMeterCandidate")))),
        ["RuntimeRateCardBody"] = StrictObj(
            ["id", "version", "meterSource", "unit", "nanoUnitsPerUnit", "modelMultipliers"],
            ("id", new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9][A-Za-z0-9._-]*$" }),
            ("version", new { type = "string", minLength = 1, maxLength = 64, pattern = "^[A-Za-z0-9][A-Za-z0-9._-]*$" }),
            ("meterSource", new { type = "string", @enum = new[] { "byok.tokens" } }),
            ("unit", new { type = "string", @enum = new[] { "USD" } }),
            ("nanoUnitsPerUnit", new { type = "number", @enum = new[] { 1000000 } }),
            ("modelMultipliers", new
            {
                type = "object",
                minProperties = 1,
                additionalProperties = new { type = "number", exclusiveMinimum = 0 },
            })),
        ["ManualRuntimeRateCardProvenance"] = StrictObj(
            ["source", "sourceUrl", "retrievedOn"],
            ("source", new { type = "string", @enum = new[] { "manual" } }),
            ("sourceUrl", new { type = "string", format = "uri" }),
            ("retrievedOn", Date())),
        ["ManualRuntimeRateCardWriteRequest"] = StrictObj(
            ["runtimeRateCardSchemaVersion", "rateCard", "provenance"],
            ("runtimeRateCardSchemaVersion", new { type = "integer", @enum = new[] { 1 } }),
            ("rateCard", Ref("RuntimeRateCardBody")),
            ("provenance", Ref("ManualRuntimeRateCardProvenance"))),
        ["RuntimeRateCard"] = StrictObj(
            ["runtimeRateCardSchemaVersion", "rateCard", "provenance"],
            ("runtimeRateCardSchemaVersion", new { type = "integer", @enum = new[] { 1 } }),
            ("rateCard", Ref("RuntimeRateCardBody")),
            ("provenance", Ref("ManualRuntimeRateCardProvenance"))),
        ["AzureRetailMeterSelection"] = StrictObj(
            ["meterId", "expectedUsdPer1M"],
            ("meterId", new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9._:-]+$" }),
            ("expectedUsdPer1M", new { type = "number", exclusiveMinimum = 0 })),
        ["AzureRetailRuntimeRateCardWriteRequest"] = StrictObj(
            ["region", "modelId", "input", "output"],
            ("region", new { type = "string", minLength = 1, maxLength = 63, pattern = "^[a-z][a-z0-9]{0,62}$" }),
            ("modelId", new { type = "string", minLength = 1, maxLength = 256, pattern = "^[A-Za-z0-9._:-]+$" }),
            ("input", Ref("AzureRetailMeterSelection")),
            ("output", Ref("AzureRetailMeterSelection")),
            ("cachedInput", Ref("AzureRetailMeterSelection"))),
        ["AzureRetailRuntimeRateCardProvenance"] = StrictObj(
            ["source", "region", "meterIds"],
            ("source", new { type = "string", @enum = new[] { "azure-retail-prices" } }),
            ("region", new { type = "string", minLength = 1, maxLength = 63, pattern = "^[a-z][a-z0-9]{0,62}$" }),
            ("meterIds", new
            {
                type = "array",
                minItems = 2,
                maxItems = 3,
                items = new { type = "string", minLength = 1, maxLength = 128, pattern = "^[A-Za-z0-9._:-]+$" },
            })),
        ["AzureRetailRuntimeRateCard"] = StrictObj(
            ["runtimeRateCardSchemaVersion", "rateCard", "provenance"],
            ("runtimeRateCardSchemaVersion", new { type = "integer", @enum = new[] { 1 } }),
            ("rateCard", Ref("RuntimeRateCardBody")),
            ("provenance", Ref("AzureRetailRuntimeRateCardProvenance"))),
        ["BindChiefOfStaffConversationRequest"] = StrictObj(["projectId", "runId"],
            ("projectId", Str()), ("runId", Str())),
        // An unavailable conversation keeps only its identifier, access, and creation time.
        ["ChiefOfStaffConversation"] = StrictObj(
            ["conversationId", "access", "projectId", "runId", "rootSessionId", "title", "requestState", "runState", "createdAt"],
            ("conversationId", Str()), ("access", Enum("available", "unavailable")),
            ("projectId", NullableStr()), ("runId", NullableStr()), ("rootSessionId", NullableStr()),
            ("title", NullableStr()),
            ("requestState", Nullable(Enum("awaiting_binding", "started", "cancelled"))),
            ("runState", Nullable(Enum("idle", "active", "blocked", "completed", "failed", "indeterminate", "cancelled"))),
            ("createdAt", Date())),
        ["ChiefOfStaffConversationPage"] = StrictObj(["items", "nextCursor"],
            ("items", Arr(Ref("ChiefOfStaffConversation"))), ("nextCursor", NullableStr())),
        ["ChiefOfStaffChecklistItem"] = StrictObj(["text", "done"],
            ("itemId", NullableStr()), ("text", new { type = "string", minLength = 1, maxLength = 500 }),
            ("done", Bool())),
        ["CreateChiefOfStaffPriorityRequest"] = StrictObj(["outcome"],
            ("outcome", new { type = "string", minLength = 1, maxLength = 200 }),
            ("notes", NullableStr()),
            ("checklist", new { type = "array", maxItems = 50, items = Ref("ChiefOfStaffChecklistItem") })),
        // Omitted fields keep their values. An empty notes value clears the notes.
        ["UpdateChiefOfStaffPriorityRequest"] = StrictObj(["expectedRevision"],
            ("expectedRevision", new { type = "integer", minimum = 1 }),
            ("outcome", new { type = "string", minLength = 1, maxLength = 200 }),
            ("notes", NullableStr()),
            ("state", Enum("active", "achieved", "dropped")),
            ("checklist", new { type = "array", maxItems = 50, items = Ref("ChiefOfStaffChecklistItem") })),
        ["ReorderChiefOfStaffPrioritiesRequest"] = StrictObj(["expectedOrderRevision", "priorityIds"],
            ("expectedOrderRevision", new { type = "integer", minimum = 0 }),
            ("priorityIds", new { type = "array", maxItems = 100, items = Str() })),
        ["AddChiefOfStaffPriorityLinkRequest"] = StrictObj(["expectedRevision", "kind", "projectId"],
            ("expectedRevision", new { type = "integer", minimum = 1 }),
            ("kind", Enum("run", "conversation", "issue", "pull_request", "artifact")),
            ("projectId", Str()), ("runId", NullableStr()), ("conversationId", NullableStr()),
            ("number", Nullable(new { type = "integer", minimum = 1 })), ("artifactId", NullableStr()),
            ("providerId", NullableStr()), ("repository", Nullable(Ref("ProjectSourceControlRepository")))),
        // Unavailable links carry only linkId, kind, and access. Issue, pull request, and artifact state is unavailable.
        ["ChiefOfStaffPriorityLink"] = StrictObj(["linkId", "kind", "access"],
            ("linkId", Str()), ("kind", Enum("run", "conversation", "issue", "pull_request", "artifact")),
            ("access", Enum("available", "missing", "unavailable")),
            ("projectId", Str()), ("runId", Str()), ("conversationId", Str()), ("number", Int()),
            ("artifactId", Str()), ("state", Str()), ("createdAt", Date()),
            ("providerId", Str()), ("repository", Ref("ProjectSourceControlRepository"))),
        ["ChiefOfStaffPriority"] = StrictObj(
            ["priorityId", "outcome", "notes", "state", "checklist", "position", "revision", "links", "createdAt", "updatedAt"],
            ("priorityId", Str()), ("outcome", Str()), ("notes", NullableStr()),
            ("state", Enum("active", "achieved", "dropped")),
            ("checklist", Arr(Ref("ChiefOfStaffChecklistItem"))), ("position", Int()), ("revision", Int()),
            ("links", Arr(Ref("ChiefOfStaffPriorityLink"))), ("createdAt", Date()), ("updatedAt", Date())),
        ["ChiefOfStaffPriorityList"] = StrictObj(["orderRevision", "items"],
            ("orderRevision", Int()), ("items", Arr(Ref("ChiefOfStaffPriority")))),
        ["AcceptRootRequest"] = Obj(["sessionId"], ("sessionId", Str())),
        // The message limit is UTF-8 bytes at the owner, not a JavaScript character count.
        ["CreateProjectRunRequest"] = Obj(["firstMessage", "expectedProjectConfigRevision"],
            ("firstMessage", new { type = "string", minLength = 1, maxLength = 32768 }),
            ("expectedProjectConfigRevision", new { type = "integer", minimum = 1 }),
            ("title", new { type = "string", minLength = 1, maxLength = 256 }),
            ("workflowId", new { type = "string", minLength = 1, maxLength = 256 }),
            ("p1SetupInvocationId", new { type = "string", format = "uuid" })),
        ["ProjectRunBinding"] = Obj(["projectId", "runId"], ("projectId", Str()), ("runId", Str())),
        ["CreateProjectRunResponse"] = Obj(["runId", "rootSessionId", "state", "binding"],
            ("runId", Str()), ("rootSessionId", Str()), ("state", Enum("awaiting_binding")),
            ("binding", Ref("ProjectRunBinding"))),
        ["StartProjectRunResponse"] = Obj(["runId", "rootSessionId", "state"],
            ("runId", Str()), ("rootSessionId", Str()), ("state", Enum("started")),
            ("runtimeStartup", NullableRef("RuntimeStartupSummary"))),
        ["CancelProjectRunRequest"] = Obj([], ("reason", new { type = "string", maxLength = 2048 })),
        // Terminal cancellations are successful no-ops, not conflicts or invented cancellation times.
        ["CancelProjectRunResponse"] = Obj(["runId", "state", "cancelledAt", "alreadyTerminal"],
            ("runId", Str()), ("state", Enum("cancelled", "completed", "failed", "indeterminate")),
            ("cancelledAt", NullableStr()), ("alreadyTerminal", Bool())),
        ["ProjectRunMessageRequest"] = Obj(["text"],
            ("text", new { type = "string", minLength = 1, maxLength = 32768 }),
            ("targetSessionId", NullableStr())),
        ["ProjectRunMessageSender"] = StrictObj(["issuer", "subject"],
            ("issuer", Str()), ("subject", Str())),
        ["ProjectRunMessageReceipt"] = StrictObj(
            ["ownerMessageId", "messageId", "threadId", "threadSequence", "projectId", "runId",
             "rootSessionId", "recipientSessionId", "status", "sender"],
            ("ownerMessageId", Uuid()), ("messageId", Uuid()), ("threadId", Uuid()),
            ("threadSequence", new { type = "integer", minimum = 1 }),
            ("projectId", Str()), ("runId", Str()), ("rootSessionId", Str()),
            ("recipientSessionId", Str()), ("status", Enum("accepted")),
            ("sender", Ref("ProjectRunMessageSender"))),
        ["ProposeCoordinatorOutcomeRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId", "specification"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()),
            ("specification", Ref("CoordinatorOutcomeSpecification"))),
        ["CoordinatorOutcomeSpecification"] = Obj(["id", "goal", "desiredOutcome", "scope", "assumptions", "clarifyingQuestions"],
            ("id", Str()), ("goal", Str()), ("desiredOutcome", Str()), ("scope", Str()),
            ("assumptions", Str()), ("clarifyingQuestions", Arr(Str()))),
        ["SelectCoordinatorWorkflowRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()),
            ("workflowId", NullableStr()), ("proposedDefinition", NullableRef("WorkflowDefinition"))),
        ["MafExecutionDispatchRequest"] = StrictObj(["expectedStateVersion", "workPlanId"],
            ("expectedStateVersion", Int()), ("workPlanId", Str()),
            ("buildTestEnvironmentId", NullableStr()),
            ("buildTestWorkspaces", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Ref("SourceControlBuildTestWorkspaceLocator"),
            }),
            ("openPullRequestWorkspaces", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Ref("SourceControlPullRequestWorkspaceLocator"),
            }),
            ("mergeInputs", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Ref("SourceControlMergeStepInput"),
            })),
        ["SourceControlBuildTestWorkspaceLocator"] = StrictObj(
            ["workspaceId", "workspaceIncarnationId", "baseSha", "branchName"],
            ("workspaceId", Str()), ("workspaceIncarnationId", Uuid()),
            ("baseSha", Str()), ("branchName", Str())),
        ["SourceControlPullRequestWorkspaceLocator"] = StrictObj(
            ["workspaceId", "workspaceIncarnationId", "baseSha", "branchName", "headSha", "baseBranch"],
            ("workspaceId", Str()), ("workspaceIncarnationId", Uuid()), ("baseSha", Str()),
            ("branchName", Str()), ("headSha", Str()), ("baseBranch", Str())),
        ["SourceControlMergeStepInput"] = StrictObj(
            ["method"], ("method", Enum("merge", "squash", "rebase")),
            ("pullRequestNumber", NullableInt()), ("expectedHeadSha", NullableStr())),
        ["MafExecutionDispatchResponse"] = StrictObj(
            ["workPlanId", "decisionStateVersion", "checkpointRevision", "dispatchedAssociationIds",
                "unavailableExecutorStepIds", "failedDependencyIds", "isComplete", "completedResults",
                "wallTimeLimitReached", "childRuntimeStartup", "completionEvidence", "taskCompletion"],
            ("workPlanId", Str()), ("decisionStateVersion", Int()), ("checkpointRevision", Int()),
            ("dispatchedAssociationIds", Arr(Str())), ("unavailableExecutorStepIds", Arr(Str())),
            ("failedDependencyIds", Arr(Str())), ("isComplete", Bool()),
            ("completedResults", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Str(),
            }),
            ("wallTimeLimitReached", Bool()),
            ("childRuntimeStartup", new Dictionary<string, object>
            {
                ["type"] = "object",
                ["additionalProperties"] = Ref("RuntimeStartupSummary"),
            }),
            ("completionEvidence", BoundedArray(Ref("RuntimeChildTurnCompletionReceipt"), 0, 512)),
            ("taskCompletion", NullableRef("MafExecutionTaskCompletionEvidence"))),
        ["MafExecutionTaskCompletionEvidence"] = StrictObj(
            ["state", "taskId", "taskRevision", "claimTaskRevision", "claimId", "taskContentSha256",
                "runId", "rootSessionId", "acceptedSelectionHash", "executionFence", "workPlanId",
                "workflowId", "definitionRevision", "associationId", "childSessionId",
                "childOutputSha256", "childReceiptSha256", "checkpointId", "checkpointRevision",
                "decisionStateVersion", "outputSetSha256", "outputWitnessProofSha256"],
            ("state", Enum("completed")), ("taskId", Str()), ("taskRevision", Int()),
            ("claimTaskRevision", Int()), ("claimId", Uuid()), ("taskContentSha256", Str()),
            ("runId", Str()), ("rootSessionId", Str()), ("acceptedSelectionHash", Str()),
            ("executionFence", Int()), ("workPlanId", Str()), ("workflowId", Str()),
            ("definitionRevision", Str()), ("associationId", Str()), ("childSessionId", Str()),
            ("childOutputSha256", Str()), ("childReceiptSha256", Str()), ("checkpointId", Str()),
            ("checkpointRevision", Int()), ("decisionStateVersion", Int()),
            ("outputSetSha256", Str()), ("outputWitnessProofSha256", Str())),
        ["GenerateProjectWorkflowRequest"] = StrictObj(
            ["runId", "sessionId", "expectedDecisionStateVersion", "prompt"],
            ("runId", Str()), ("sessionId", Str()), ("expectedDecisionStateVersion", Int()), ("prompt", Str())),
        ["GenerateProjectWorkPlanRequest"] = StrictObj(
            ["runId", "sessionId", "expectedDecisionStateVersion", "workflowJobId", "taskId", "taskRevision"],
            ("runId", Str()), ("sessionId", Str()), ("expectedDecisionStateVersion", Int()),
            ("workflowJobId", Uuid()), ("taskId", Str()), ("taskRevision", Int())),
        ["WorkflowGenerationArtifactSummary"] = StrictObj(
            ["artifactId", "workflowId", "definitionRevision"],
            ("artifactId", Uuid()), ("workflowId", Str()), ("definitionRevision", Str())),
        ["WorkflowGenerationFailure"] = StrictObj(
            ["code", "message"], ("code", Str()), ("message", Str())),
        ["WorkflowGenerationJobEnvelope"] = StrictObj(
            ["jobId", "status", "projectId", "runId", "sessionId", "createdAt", "updatedAt",
                "statusUrl", "resultUrl", "artifact", "failure"],
            ("jobId", Uuid()), ("status", Enum("queued", "running", "completed", "failed", "cancelled")),
            ("projectId", Str()), ("runId", Str()), ("sessionId", Str()),
            ("createdAt", Date()), ("updatedAt", Date()), ("statusUrl", Str()), ("resultUrl", Str()),
            ("artifact", NullableRef("WorkflowGenerationArtifactSummary")),
            ("failure", NullableRef("WorkflowGenerationFailure"))),
        ["WorkflowGenerationZeroCreditNoSendProof"] = StrictObj(
            ["nativeRequestId", "runtimeInstanceId", "registrationRevision", "executionFence",
                "stage", "code", "receiptSha256", "observedEventCount", "rangeComplete",
                "beforeCursorSha256", "afterCursorSha256", "recordedAt", "verifiedAt"],
            ("nativeRequestId", Uuid()), ("runtimeInstanceId", Uuid()),
            ("registrationRevision", Int()), ("executionFence", Int()),
            ("stage", Enum("hostPreQueue")), ("code", Enum("hardLimitZero")),
            ("receiptSha256", Str()), ("observedEventCount", Int()),
            ("rangeComplete", Bool()), ("beforeCursorSha256", Str()), ("afterCursorSha256", Str()),
            ("recordedAt", Date()), ("verifiedAt", Date())),
        ["WorkflowGenerationJobStatusEnvelope"] = StrictObj(
            ["jobId", "status", "projectId", "runId", "sessionId", "createdAt", "updatedAt",
                "statusUrl", "resultUrl", "artifact", "failure"],
            ("jobId", Uuid()), ("status", Enum("queued", "running", "completed", "failed", "cancelled")),
            ("projectId", Str()), ("runId", Str()), ("sessionId", Str()),
            ("createdAt", Date()), ("updatedAt", Date()), ("statusUrl", Str()), ("resultUrl", Str()),
            ("artifact", NullableRef("WorkflowGenerationArtifactSummary")),
            ("failure", NullableRef("WorkflowGenerationFailure")),
            ("zeroCreditNoSend", Ref("WorkflowGenerationZeroCreditNoSendProof"))),
        ["WorkflowGenerationJobResult"] = StrictObj(
            ["jobId", "artifactId", "workflowDefinition", "definitionSha256", "nativeCompletion",
                "configurationRevision", "acceptedSelectionHash"],
            ("jobId", Uuid()), ("artifactId", Uuid()), ("workflowDefinition", Ref("WorkflowDefinition")),
            ("definitionSha256", Str()), ("nativeCompletion", Ref("RuntimeRootTurnCompletionEvidence")),
            ("configurationRevision", Int()), ("acceptedSelectionHash", Str())),
        ["WorkPlanGenerationJobEnvelope"] = StrictObj(
            ["jobId", "status", "projectId", "runId", "sessionId", "createdAt", "updatedAt",
                "statusUrl", "resultUrl", "workPlanId", "failure"],
            ("jobId", Uuid()), ("status", Enum("queued", "running", "completed", "failed", "cancelled")),
            ("projectId", Str()), ("runId", Str()), ("sessionId", Str()),
            ("createdAt", Date()), ("updatedAt", Date()), ("statusUrl", Str()), ("resultUrl", Str()),
            ("workPlanId", NullableStr()), ("failure", NullableRef("WorkflowGenerationFailure"))),
        ["WorkPlanGenerationJobResult"] = StrictObj(
            ["jobId", "workflowJobId", "taskId", "taskRevision", "plan", "nativeCompletion",
                "configurationRevision", "acceptedSelectionHash"],
            ("jobId", Uuid()), ("workflowJobId", Uuid()), ("taskId", Str()), ("taskRevision", Int()),
            ("plan", Ref("WorkPlan")), ("nativeCompletion", Ref("RuntimeRootTurnCompletionEvidence")),
            ("configurationRevision", Int()), ("acceptedSelectionHash", Str())),
        ["WorkflowDefinition"] = Obj(["id", "revision", "catalogVersion", "origin", "maximumWorkItems", "steps"],
            ("id", Str()), ("revision", Str()), ("catalogVersion", Str()), ("origin", Enum("builtIn", "generated")),
            ("maximumWorkItems", Int()), ("steps", Arr(Ref("WorkflowStepDefinition")))),
        ["CoordinationExecutionPlanSnapshot"] = Obj(
            ["session", "acceptedSelectionHash", "executionFence", "decisionStateVersion",
                "workPlan", "savedPlanFingerprint", "checkpoint", "children", "recovery"],
            ("session", Ref("SessionIdentity")), ("acceptedSelectionHash", Str()),
            ("executionFence", Int()), ("decisionStateVersion", Int()),
            ("workPlan", Ref("WorkPlanSnapshot")),
            ("savedPlanFingerprint", Ref("CoordinationSavedPlanFingerprint")),
            ("checkpoint", NullableRef("CoordinationExecutionCheckpointSnapshot")),
            ("children", BoundedArray(Ref("CoordinationExecutionChildSnapshot"), 0, 512)),
            ("recovery", NullableRef("CoordinationExecutionRecoverySnapshot"))),
        ["CoordinationSavedPlanFingerprint"] = StrictObj(
            ["version", "sha256"],
            ("version", new { type = "integer", minimum = 1, maximum = 1 }),
            ("sha256", new { type = "string", pattern = "^[0-9a-f]{64}$" })),
        ["CheckpointRecoveryEventPage"] = StrictObj(
            ["session", "operationId", "watermark", "events", "nextCursor", "hasMore"],
            ("session", Ref("SessionIdentity")), ("operationId", Uuid()), ("watermark", Int()),
            ("events", BoundedArray(Ref("CheckpointRecoveryEvent"), 0, 200)),
            ("nextCursor", NullableStr()), ("hasMore", Bool())),
        ["CheckpointRecoveryEvent"] = StrictObj(
            ["eventId", "sequence", "eventType", "eventVersion", "occurredAt", "operationId", "status"],
            ("eventId", Uuid()), ("sequence", Int()), ("eventType", Str()), ("eventVersion", Int()),
            ("occurredAt", Date()), ("operationId", Uuid()), ("status", Ref("CheckpointRecoveryEventStatus")),
            ("runtimeEffectsState", NullableStr())),
        ["CheckpointRecoveryEventStatus"] = StrictObj(
            ["phase", "sourceCheckpointId", "sourceCheckpointRevision", "previousExecutionFence",
                "executionFence", "previousRuntimeInstanceId", "previousRegistrationRevision"],
            ("phase", Enum("pending", "ready", "blocked", "indeterminate", "failed")),
            ("sourceCheckpointId", Str()), ("sourceCheckpointRevision", Int()),
            ("previousExecutionFence", Int()), ("executionFence", Int()),
            ("previousRuntimeInstanceId", Uuid()), ("previousRegistrationRevision", Int()),
            ("currentStep", NullableStr()), ("reasonCode", NullableStr()), ("recoveryMaterialMode", NullableStr()),
            ("boundaryKind", NullableStr()), ("dispatchHeld", NullableBool()),
            ("sourceCheckpointHash", NullableStr()), ("recoveryCheckpointId", NullableStr()),
            ("recoveryCheckpointRevision", NullableInt()), ("recoveryCheckpointHash", NullableStr()),
            ("decisionStateVersion", NullableInt()), ("runtimeInstanceId", NullableUuid()),
            ("registrationRevision", NullableInt()), ("childManifestSha256", NullableStr())),
        ["WorkPlanSnapshot"] = Obj(
            ["workflow", "plan", "isolationProviderBinding"],
            ("workflow", Ref("ExecutionPlanWorkflowDefinitionSnapshot")), ("plan", Ref("WorkPlan")),
            ("isolationProviderBinding", NullableRef("PinnedProviderBinding"))),
        ["ExecutionPlanWorkflowDefinitionSnapshot"] = Obj(
            ["definition", "requiresFirstUseConfirmation"],
            ("definition", Ref("ExecutionPlanWorkflowDefinition")), ("requiresFirstUseConfirmation", Bool())),
        ["ExecutionPlanWorkflowDefinition"] = Obj(
            ["id", "revision", "catalogVersion", "origin", "maximumWorkItems", "steps"],
            ("id", Str()), ("revision", Str()), ("catalogVersion", Str()),
            ("origin", Enum("builtIn", "generated")), ("maximumWorkItems", Int()),
            ("steps", Arr(Ref("ExecutionPlanWorkflowStepDefinition")))),
        ["ExecutionPlanWorkflowStepDefinition"] = Obj(
            ["id", "purpose", "mode", "order", "cardinality", "dependsOn", "allowedRoles",
                "allowedPhases", "allowedIsolationChoices", "requiredProviderCapabilities",
                "fixedWork", "platformGate", "buildTestCommand"],
            ("id", Str()), ("purpose", Str()), ("mode", Enum("fixed", "open", "platform")),
            ("order", Int()),
            ("cardinality", Obj(["minimum", "maximum"], ("minimum", Int()), ("maximum", Int()))),
            ("dependsOn", Arr(Str())), ("allowedRoles", Arr(Str())), ("allowedPhases", Arr(Str())),
            ("allowedIsolationChoices", Arr(Str())), ("requiredProviderCapabilities", Arr(Str())),
            ("modelTaskKind", Nullable(Enum("planning", "review", "design", "security", "creativeWriting",
                "complex", "codeWriting", "straightforward"))),
            ("fixedWork", Nullable(Obj(["title", "task", "roleId", "phase", "isolationChoice", "declaredOutputs"],
                ("title", Str()), ("task", Str()), ("roleId", Str()), ("phase", Str()),
                ("isolationChoice", Str()), ("declaredOutputs", Arr(Str()))))),
            ("platformGate", Nullable(Enum("buildTest", "preview", "responsibleAi", "rubberDuck",
                "independentReview", "openPullRequest", "merge", "scribe", "publish"))),
            ("buildTestCommand", NullableRef("ExecutionPlanWorkflowBuildTestCommand"))),
        ["ExecutionPlanWorkflowBuildTestCommand"] = Obj(
            ["executionProfileReference", "executableReference", "arguments", "workingDirectory", "outputs"],
            ("executionProfileReference", Str()), ("executableReference", Str()),
            ("arguments", Arr(Str())), ("workingDirectory", Str()),
            ("outputs", Arr(Ref("ExecutionPlanWorkflowBuildTestOutput"))),
            ("workspaceSource", Ref("SandboxBuildTestWorkspaceSource"))),
        ["ExecutionPlanWorkflowBuildTestOutput"] = Obj(
            ["name", "relativePath", "required", "maximumBytes"],
            ("name", Str()), ("relativePath", Str()), ("required", Bool()), ("maximumBytes", Int())),
        ["SandboxBuildTestWorkspaceSource"] = StrictObj(
            ["contractVersion", "identity", "tenantId", "actorIssuer", "actorSubject",
                "sourceControlPinId", "acceptedSelectionHash", "sourceControlResource", "workspaceId",
                "workspaceIncarnationId", "branchName", "baseSha", "baselineTreeSha", "seedReference",
                "seedSha256", "seedByteLength", "bundleSha256", "bundleByteLength",
                "baselineManifestSha256", "baselineManifestByteLength"],
            ("contractVersion", Int()), ("identity", Ref("SessionIdentity")), ("tenantId", Str()),
            ("actorIssuer", Str()), ("actorSubject", Str()), ("sourceControlPinId", Str()),
            ("acceptedSelectionHash", Str()), ("sourceControlResource", Ref("ProviderResourceRef")),
            ("workspaceId", Str()), ("workspaceIncarnationId", Uuid()), ("branchName", Str()),
            ("baseSha", Str()), ("baselineTreeSha", Str()), ("seedReference", Str()),
            ("seedSha256", Str()), ("seedByteLength", Int()), ("bundleSha256", Str()),
            ("bundleByteLength", Int()), ("baselineManifestSha256", Str()),
            ("baselineManifestByteLength", Int())),
        ["CoordinationExecutionCheckpointSnapshot"] = Obj(
            ["checkpointId", "revision", "payloadHash", "parentCheckpointId", "hasParentMetadata",
                "workPlanId", "decisionStateVersion", "progress"],
            ("checkpointId", Str()), ("revision", Int()), ("payloadHash", Str()),
            ("parentCheckpointId", NullableStr()), ("hasParentMetadata", Bool()),
            ("workPlanId", Str()), ("decisionStateVersion", Int()),
            ("progress", Ref("CoordinationExecutionProgressSnapshot"))),
        ["CoordinationExecutionProgressSnapshot"] = Obj(
            ["workItems", "nonModelSteps", "fixedWorkItems", "pendingDispatches"],
            ("workItems", Arr(Ref("CoordinationExecutionProgressEntry"))),
            ("nonModelSteps", Arr(Ref("CoordinationExecutionProgressEntry"))),
            ("fixedWorkItems", Arr(Ref("CoordinationExecutionProgressEntry"))),
            ("pendingDispatches", Arr(Ref("CoordinationExecutionPendingDispatchSnapshot")))),
        ["CoordinationExecutionProgressEntry"] = Obj(
            ["id", "state"], ("id", Str()), ("state", Str())),
        ["CoordinationExecutionPendingDispatchSnapshot"] = Obj(
            ["associationId", "childSessionId", "messageId", "promptHash"],
            ("associationId", Str()), ("childSessionId", Str()),
            ("messageId", Uuid()), ("promptHash", Str())),
        ["CoordinationExecutionChildSnapshot"] = Obj(
            ["sessionId", "parentSessionId", "workPlanItemId", "associationId", "lifecycle",
                "executionFence", "detached", "dispatchMessageId", "promptHash",
                "startupBindingHash", "resultHash", "turnReceiptHash"],
            ("sessionId", Str()), ("parentSessionId", NullableStr()),
            ("workPlanItemId", NullableStr()), ("associationId", Str()), ("lifecycle", Str()),
            ("executionFence", Int()), ("detached", Bool()), ("dispatchMessageId", Uuid()),
            ("promptHash", Str()), ("startupBindingHash", Str()),
            ("resultHash", NullableStr()), ("turnReceiptHash", NullableStr()),
            ("completedReceiptLink", Ref("CoordinationCompletedReceiptLink"))),
        ["CoordinationCompletedReceiptLink"] = Obj(
            ["messageId", "receiptHash"], ("messageId", Uuid()),
            ("receiptHash", new { type = "string", pattern = "^[0-9a-f]{64}$" })),
        ["CoordinationExecutionRecoverySnapshot"] = Obj(
            ["operationId", "selectionHash", "workPlanId", "workPlanHash", "workflowHash",
                "sourceCheckpointId", "sourceCheckpointRevision", "sourceCheckpointHash",
                "sourceExecutionFence", "sourceDecisionStateVersion", "holdFence", "manifestHash",
                "members", "phase", "currentStep", "dispatchHeld"],
            ("operationId", Uuid()), ("selectionHash", Str()), ("workPlanId", Str()),
            ("workPlanHash", Str()), ("workflowHash", Str()), ("sourceCheckpointId", Str()),
            ("sourceCheckpointRevision", Int()), ("sourceCheckpointHash", Str()),
            ("sourceExecutionFence", Int()), ("sourceDecisionStateVersion", Int()),
            ("holdFence", Int()), ("manifestHash", Str()),
            ("members", BoundedArray(Ref("CoordinationExecutionRecoveryMemberSnapshot"), 0, 512)),
            ("phase", Str()), ("currentStep", Str()), ("dispatchHeld", NullableBool())),
        ["CoordinationExecutionRecoveryMemberSnapshot"] = Obj(
            ["associationId", "sessionId", "workPlanItemId", "workflowStepId", "agentId",
                "modelSelectionReference", "isolationProviderId", "messageId", "promptHash",
                "startupBindingHash", "spawnCommandHash", "messageStatus", "messageRequestHash",
                "progress", "disposition", "resultHash", "turnReceiptHash", "memberHash"],
            ("associationId", Str()), ("sessionId", Str()), ("workPlanItemId", NullableStr()),
            ("workflowStepId", Str()), ("agentId", Str()), ("modelSelectionReference", Str()),
            ("isolationProviderId", Str()), ("messageId", Uuid()), ("promptHash", Str()),
            ("startupBindingHash", Str()), ("spawnCommandHash", Str()),
            ("messageStatus", NullableStr()), ("messageRequestHash", NullableStr()),
            ("progress", Str()), ("disposition", Str()), ("resultHash", NullableStr()),
            ("turnReceiptHash", NullableStr()), ("memberHash", Str())),
        ["PinnedProviderBinding"] = Obj(
            ["runId", "seam", "providerId", "adapterVersion", "optionsSchemaVersion",
                "optionsRevision", "hosting", "resource", "negotiatedCapabilities"],
            ("runId", Str()), ("seam", ProviderSeamSchema()), ("providerId", Str()),
            ("adapterVersion", Str()), ("optionsSchemaVersion", Int()), ("optionsRevision", Str()),
            ("hosting", Enum("inProcess", "sidecar", "remoteService", "kubernetesController", "managedRuntime")),
            ("resource", Ref("ProviderResourceRef")), ("negotiatedCapabilities", Arr(Str()))),
        ["ProviderResourceRef"] = Obj(
            ["seam", "providerId", "resourceId", "generation"],
            ("seam", ProviderSeamSchema()), ("providerId", Str()), ("resourceId", Str()),
            ("generation", Int())),
        ["WorkflowStepDefinition"] = Obj(["id", "purpose", "mode", "order", "cardinality", "dependsOn", "allowedRoles", "allowedPhases", "allowedIsolationChoices", "requiredProviderCapabilities"],
            ("id", Str()), ("purpose", Str()), ("mode", Enum("fixed", "open", "platform")), ("order", Int()),
            ("cardinality", Obj(["minimum", "maximum"], ("minimum", Int()), ("maximum", Int()))),
            ("dependsOn", Arr(Str())), ("allowedRoles", Arr(Str())), ("allowedPhases", Arr(Str())),
            ("allowedIsolationChoices", Arr(Str())), ("requiredProviderCapabilities", Arr(Str())),
            ("modelTaskKind", Nullable(Enum("planning", "review", "design", "security", "creativeWriting", "complex",
                "codeWriting", "straightforward"))),
            ("fixedWork", Nullable(Obj(["title", "task", "roleId", "phase", "isolationChoice", "declaredOutputs"],
                ("title", Str()), ("task", Str()), ("roleId", Str()), ("phase", Str()),
                ("isolationChoice", Str()), ("declaredOutputs", Arr(Str()))))),
            ("platformGate", Nullable(Enum("buildTest", "preview", "responsibleAi", "rubberDuck", "independentReview", "openPullRequest", "merge", "scribe", "publish")))),
        ["ProposeCoordinatorWorkPlanRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId", "plan"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()), ("plan", Ref("WorkPlan"))),
        ["ReviseCoordinatorWorkPlanRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId", "revisedPlan"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()), ("revisedPlan", Ref("WorkPlan"))),
        ["WorkPlan"] = Obj(["id", "workflowId", "definitionRevision", "catalogVersion", "items"],
            ("id", Str()), ("workflowId", Str()), ("definitionRevision", Str()), ("catalogVersion", Str()),
            ("denyAllTools", Bool()),
            ("textOnlyGenerationJobId", Nullable(Uuid())),
            ("items", Arr(Obj(["id", "workflowStepId", "title", "task", "roleId", "agentId", "phase", "modelSelectionReference", "isolationProviderId", "isolationChoice", "dependsOn", "declaredOutputs"],
                ("id", Str()), ("workflowStepId", Str()), ("title", Str()), ("task", Str()), ("roleId", Str()),
                ("agentId", Str()), ("phase", Str()), ("modelSelectionReference", Str()),
                ("isolationProviderId", Str()), ("isolationChoice", Str()), ("dependsOn", Arr(Str())),
                ("declaredOutputs", Arr(Str())))))),
        ["RequestCoordinatorAssemblyRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "request"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("request", Ref("CoordinatorAssemblyRequest"))),
        ["CoordinatorAssemblyRequest"] = Obj(["requestId", "workflowId", "definitionRevision", "workPlanId", "workflowStepId", "gate"],
            ("requestId", Str()), ("workflowId", Str()), ("definitionRevision", Str()), ("workPlanId", Str()),
            ("workflowStepId", Str()),
            ("gate", Enum("buildTest", "preview", "responsibleAi", "rubberDuck", "independentReview", "openPullRequest", "merge", "scribe", "publish"))),
        ["AnswerCoordinatorGateRequest"] = Obj(["expectedStateVersion", "idempotencyKey"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("choiceId", NullableStr()), ("freeformAnswer", NullableStr())),
        ["ResolveCoordinatorGateRequest"] = Obj(["expectedStateVersion", "idempotencyKey"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str())),
        ["AskCoordinatorQuestionRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId", "questionId", "prompt", "allowedChoices", "allowsFreeform"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()), ("questionId", Str()),
            ("prompt", Str()), ("allowedChoices", Arr(Str())), ("allowsFreeform", Bool())),
        ["AskNextOutcomeClarifyingQuestionRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str())),
        ["RequestCoordinatorApprovalRequest"] = Obj(["expectedStateVersion", "idempotencyKey", "requestId", "subjectId"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str()), ("requestId", Str()),
            ("subjectId", Str()), ("prompt", NullableStr())),
        ["AcknowledgeCoordinatorGateRequest"] = Obj(["expectedStateVersion", "idempotencyKey"],
            ("expectedStateVersion", Int()), ("idempotencyKey", Str())),
        ["RegisterChildRequest"] = Obj(["sessionId"], ("sessionId", Str()), ("workPlanItemId", NullableStr())),
        ["SpawnSessionRequest"] = Obj(["sessionId", "kind", "idempotencyKey", "kickoff"],
            ("sessionId", Str()), ("kind", Enum("coordinator", "childWork", "scribe", "operatorChat", "childRun")),
            ("idempotencyKey", Str()), ("kickoff", Str()), ("userQuote", NullableStr()),
            ("coordinatorInstructions", NullableStr()), ("workPlanItemId", NullableStr())),
        ["SessionTreeCommandRequest"] = Obj(["executionFence", "idempotencyKey"],
            ("executionFence", Int()), ("idempotencyKey", Str())),
        ["CoordinationSessionForkRequest"] = Obj(["executionFence", "idempotencyKey", "targetSessionId", "sourceEventId", "sourceCursor", "kind"],
            ("executionFence", Int()), ("idempotencyKey", Str()), ("targetSessionId", Str()),
            ("sourceEventId", Uuid()), ("sourceCursor", Str()),
            ("kind", Enum("coordinator", "childWork", "scribe", "operatorChat", "childRun"))),
        ["SubscribeToIdleRequest"] = Obj(["subscriberSessionId", "executionFence", "idempotencyKey", "mode"],
            ("subscriberSessionId", Str()), ("executionFence", Int()), ("idempotencyKey", Str()), ("mode", Enum("once", "always"))),
        ["SteerSessionRequest"] = Obj(["recipientSessionId", "idempotencyKey", "deliveryMode", "action", "instruction"],
            ("recipientSessionId", Str()), ("idempotencyKey", Str()), ("deliveryMode", Enum("immediate", "enqueue")),
            ("action", Enum("stop", "redirect", "amend")), ("instruction", AnyJson()),
            ("userQuote", NullableStr()), ("coordinatorInstructions", NullableStr())),
        ["CoordinationMessageRequest"] = Obj(["recipientSessionId", "idempotencyKey", "deliveryMode", "purpose", "kind", "payload"],
            ("recipientSessionId", Str()), ("idempotencyKey", Str()), ("deliveryMode", Enum("immediate", "enqueue")),
            ("purpose", Enum("progress", "handoff", "needsInput", "error", "steering", "question", "approvalRequest", "proposal")),
            ("kind", Enum("text", "steering", "question", "approval", "proposal")), ("payload", AnyJson()),
            ("threadId", NullableUuid()), ("replyToId", NullableUuid()), ("requestId", NullableStr()),
            ("replyCorrelationId", NullableStr()), ("userQuote", NullableStr()), ("coordinatorInstructions", NullableStr())),
        ["TurnBoundaryRequest"] = Obj(["executionFence", "expectedStateVersion"],
            ("executionFence", Int()), ("expectedStateVersion", Int())),
        ["FinishTurnRequest"] = Obj(["executionFence", "expectedStateVersion", "completion"],
            ("executionFence", Int()), ("expectedStateVersion", Int()), ("completion", Enum("idle", "blocked", "completed"))),
        ["ReportRunFailureRequest"] = Obj(["executionFence", "expectedRunStateVersion", "expectedSessionStateVersion", "idempotencyKey", "state", "causeCode", "reference"],
            ("executionFence", Int()), ("expectedRunStateVersion", Int()), ("expectedSessionStateVersion", Int()),
            ("idempotencyKey", Str()), ("state", Enum("failed", "indeterminate")),
            ("causeCode", Str()), ("reference", Str())),
        ["RecoverRunExecutionRequest"] = Obj(["executionFence", "expectedRunStateVersion", "idempotencyKey", "causeCode", "reference"],
            ("executionFence", Int()), ("expectedRunStateVersion", Int()), ("idempotencyKey", Str()),
            ("causeCode", Str()), ("reference", Str()),
            ("checkpointRecovery", NullableRef("CheckpointRecoveryRequest"))),
        ["CheckpointRecoveryRequest"] = Obj(
            ["sourceCheckpointId", "sourceCheckpointRevision", "expectedDecisionStateVersion",
                "runtimeInstanceId", "registrationRevision", "acceptedSelectionHash"],
            ("sourceCheckpointId", Str()), ("sourceCheckpointRevision", Int()),
            ("expectedDecisionStateVersion", Int()), ("runtimeInstanceId", Uuid()),
            ("registrationRevision", Int()), ("acceptedSelectionHash", Str())),
        ["AddressedMessageClaimFenceRequest"] = Obj(["claimFence"], ("claimFence", Int())),

        ["AcceptedRoot"] = Obj(["projectId", "runId", "rootSessionId", "executionFence", "stateVersion", "logicalTurnOrdinal", "executionState"],
            ("projectId", Str()), ("runId", Str()), ("rootSessionId", Str()), ("executionFence", Int()),
            ("stateVersion", Int()), ("logicalTurnOrdinal", Int()), ("executionState", Str())),
        ["CoordinatorDecisionOperationResponse"] = Obj(["decisionId", "stateVersion", "accepted", "executionFence", "pendingGate", "issues"],
            ("decisionId", Uuid()), ("stateVersion", Int()), ("accepted", Bool()), ("executionFence", Int()),
            ("pendingGate", NullableRef("CoordinatorGateRequest")), ("issues", Arr(Ref("WorkflowValidationIssue"))),
            ("transitionValue", AnyJson())),
        ["CoordinatorGateRequest"] = Obj(["requestId", "kind", "subjectId", "authorizedActorId", "fence", "allowedChoices", "allowsFreeform"],
            ("requestId", Str()), ("kind", Enum("outcomeConfirmation", "generatedWorkflowConfirmation", "workPlanConfirmation", "scopeChangeConfirmation", "question", "approval")),
            ("subjectId", Str()), ("authorizedActorId", Str()), ("fence", Int()), ("allowedChoices", Arr(Str())),
            ("allowsFreeform", Bool()), ("prompt", NullableStr()), ("resolvesOutcomeClarification", Bool())),
        ["WorkflowValidationIssue"] = Obj(["code", "path", "message"],
            ("code", Str()), ("path", Str()), ("message", Str())),
        ["OwnerRunStatus"] = Obj(["projectId", "runId", "rootSessionId", "executionFence", "logicalTurnOrdinal", "executionState", "stateVersion"],
            ("projectId", Str()), ("runId", Str()), ("rootSessionId", Str()), ("executionFence", Int()),
            ("logicalTurnOrdinal", Int()), ("executionState", Str()), ("stateVersion", Int()),
            ("causeCode", NullableStr()), ("reference", NullableStr()),
            ("checkpointRecovery", NullableRef("CheckpointRecoveryStatus")),
            ("runtimeCleanup", NullableRef("RuntimeCleanupSummary"))),
        ["RuntimeCleanupSummary"] = StrictObj(
            ["state", "total", "pending", "complete"],
            ("state", Enum("complete", "pending")), ("total", Int()), ("pending", Int()), ("complete", Int())),
        ["RunExecutionTransitionResult"] = Obj(["operationId", "session", "previousState", "state", "previousExecutionFence", "executionFence", "logicalTurnOrdinal", "previousSessionStateVersion", "sessionStateVersion", "previousRunStateVersion", "runStateVersion", "fencedSessions", "isDuplicate"],
            ("operationId", Uuid()), ("session", Ref("SessionIdentity")), ("previousState", Str()), ("state", Str()),
            ("previousExecutionFence", Int()), ("executionFence", Int()), ("logicalTurnOrdinal", Int()),
            ("previousSessionStateVersion", Int()), ("sessionStateVersion", Int()), ("previousRunStateVersion", Int()),
            ("runStateVersion", Int()), ("causeCode", NullableStr()), ("reference", NullableStr()),
            ("previousCauseCode", NullableStr()), ("previousReference", NullableStr()),
            ("checkpointRecovery", NullableRef("CheckpointRecoveryStatus")),
            ("fencedSessions", Arr(Ref("SessionExecutionFenceChange"))), ("isDuplicate", Bool())),
        ["CheckpointRecoveryStatus"] = Obj(
            ["phase", "sourceCheckpointId", "sourceCheckpointRevision", "previousExecutionFence",
                "executionFence", "previousRuntimeInstanceId", "previousRegistrationRevision",
                "currentStep", "decisionStateVersion"],
            ("phase", Enum("pending", "ready", "blocked", "indeterminate", "failed")),
            ("sourceCheckpointId", Str()), ("sourceCheckpointRevision", Int()),
            ("previousExecutionFence", Int()), ("executionFence", Int()),
            ("previousRuntimeInstanceId", Uuid()), ("previousRegistrationRevision", Int()),
            ("operationId", NullableUuid()),
            ("currentStep", Str()), ("reasonCode", NullableStr()),
            ("sourceCheckpointHash", NullableStr()), ("recoveryCheckpointId", NullableStr()),
            ("recoveryCheckpointRevision", NullableInt()), ("recoveryCheckpointHash", NullableStr()),
            ("supersedesOperationId", NullableUuid()), ("supersessionReceiptId", NullableUuid()),
            ("supersessionPayloadHash", NullableStr()), ("supersededByOperationId", NullableUuid()),
            ("supersededByReceiptId", NullableUuid()), ("supersededByPayloadHash", NullableStr()),
            ("runtimeInstanceId", NullableUuid()),
            ("registrationRevision", NullableInt()), ("decisionStateVersion", Int()),
            ("recoveryMaterialMode", Nullable(Enum("nativeCache", "journalRebuild"))),
            ("boundaryKind", Nullable(Enum("childJoin"))),
            ("dispatchHeld", NullableBool()), ("childManifestSha256", NullableStr()),
            ("gateRequestId", NullableStr()), ("gateAuthorizedActorId", NullableStr())),
        ["SessionExecutionFenceChange"] = Obj(["sessionId", "state", "stateVersion"],
            ("sessionId", Str()), ("state", Str()), ("stateVersion", Int())),
        ["CoordinatorDecisionStateView"] = Obj(["stateVersion", "executionFence", "outcomeConfirmed", "workflowConfirmed", "canDecompose", "canDispatch", "pendingGate"],
            ("stateVersion", Int()), ("executionFence", Int()), ("outcomeConfirmed", Bool()), ("workflowConfirmed", Bool()),
            ("canDecompose", Bool()), ("canDispatch", Bool()), ("pendingGate", NullableRef("CoordinatorGateRequest"))),
        ["RuntimeObservationV1"] = StrictObj(
            ["contractVersion", "registration", "execution", "creditGuard", "dispatches", "toolReservations"],
            ("contractVersion", Int()),
            ("registration", Ref("RuntimeObservationRegistrationSection")),
            ("execution", Ref("RuntimeObservationExecutionSection")),
            ("creditGuard", Ref("RuntimeObservationCreditGuardSection")),
            ("dispatches", Ref("RuntimeObservationDispatchesSection")),
            ("toolReservations", Ref("RuntimeObservationToolReservationsSection"))),
        ["RuntimeObservationV2"] = StrictObj(
            ["contractVersion", "binding", "acceptedLimits", "totals", "creditGuard", "history"],
            ("contractVersion", Int()), ("binding", Ref("RuntimeObservationV2Binding")),
            ("acceptedLimits", Ref("RuntimeObservationV2Limits")),
            ("totals", Ref("RuntimeObservationV2Totals")),
            ("creditGuard", Ref("RuntimeObservationCreditGuardSection")),
            ("history", Ref("RuntimeObservationV2History"))),
        ["RuntimeObservationV2Binding"] = StrictObj(
            ["projectId", "runId", "rootSessionId", "sessionId", "isRoot", "acceptedSelectionHash",
                "currentExecutionFence", "sessionExecutionFence", "runtimeInstanceId",
                "registrationRevision", "observedAt"],
            ("projectId", Str()), ("runId", Str()), ("rootSessionId", Str()), ("sessionId", Str()),
            ("isRoot", Bool()), ("acceptedSelectionHash", Str()), ("currentExecutionFence", Int()),
            ("sessionExecutionFence", Int()), ("runtimeInstanceId", NullableUuid()),
            ("registrationRevision", NullableInt()), ("observedAt", Date())),
        ["RuntimeObservationV2Limits"] = StrictObj(
            ["maxModelTurns", "maxToolCalls", "maxPromptTokens", "copilotSoftCreditLimit",
                "copilotHardCreditLimit", "creditUnit", "creditScope"],
            ("maxModelTurns", NullableInt()), ("maxToolCalls", NullableInt()),
            ("maxPromptTokens", NullableInt()), ("copilotSoftCreditLimit", NullableNumber()),
            ("copilotHardCreditLimit", NullableNumber()), ("creditUnit", Str()), ("creditScope", Str())),
        ["RuntimeObservationV2Totals"] = StrictObj(
            ["modelSlotsReserved", "modelSlotsConsumed", "nativeSendsKnown", "nativeSendsUncertain",
                "toolSlotsReserved", "toolSlotsConsumed"],
            ("modelSlotsReserved", Ref("RuntimeObservationCount")),
            ("modelSlotsConsumed", Ref("RuntimeObservationCount")),
            ("nativeSendsKnown", Ref("RuntimeObservationCount")),
            ("nativeSendsUncertain", Ref("RuntimeObservationCount")),
            ("toolSlotsReserved", Ref("RuntimeObservationCount")),
            ("toolSlotsConsumed", Ref("RuntimeObservationCount"))),
        ["RuntimeObservationCount"] = StrictObj(
            ["state", "value", "reason"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableInt()), ("reason", NullableStr())),
        ["RuntimeObservationV2History"] = StrictObj(
            ["snapshotId", "highWatermark", "complete", "coverageStart", "incompleteReason",
                "exactAttempt", "items", "nextCursor", "exactUnavailableReason"],
            ("snapshotId", Uuid()), ("highWatermark", Int()), ("complete", Bool()),
            ("coverageStart", NullableDate()), ("incompleteReason", NullableStr()),
            ("exactAttempt", Bool()), ("items", BoundedArray(Ref("RuntimeObservationV2Fact"), 0, 100)),
            ("nextCursor", NullableStr()), ("exactUnavailableReason", NullableStr())),
        ["RuntimeObservationV2Fact"] = StrictObj(
            ["factId", "sequence", "kind", "projectId", "runId", "attemptId", "dispatchId", "sessionId",
                "executionFence", "runtimeInstanceId", "registrationRevision", "acceptedSelectionHash",
                "ownerRevision", "limitKind", "configuredValue", "observedValue", "unit", "scope",
                "stage", "reasonCode", "consumedCount", "reservedCount", "recordedAt", "ownerDecision",
                "nativeNoSend", "toolPermission", "toolExecution", "accountedThroughLedgerEventCount",
                "softWarningEmitted", "hardCapExhausted", "checkpointId", "checkpointRevision",
                "checkpointHash", "checkpointDecisionStateVersion", "workPlanId", "associationId"],
            ("factId", Uuid()), ("sequence", NullableInt()),
            ("kind", Enum("coverageStarted", "modelTurnReserved", "toolInvocationReserved", "denied",
                "creditGuardChanged", "nativeNoSend", "toolPermissionRejected")),
            ("projectId", Str()), ("runId", Str()), ("attemptId", NullableUuid()),
            ("dispatchId", NullableUuid()), ("sessionId", Str()), ("executionFence", Int()),
            ("runtimeInstanceId", NullableUuid()), ("registrationRevision", NullableInt()),
            ("acceptedSelectionHash", Str()), ("ownerRevision", NullableInt()),
            ("limitKind", EnumOrNull("modelTurns", "toolCalls", "copilotHardCredits")),
            ("configuredValue", NullableNumber()), ("observedValue", NullableNumber()),
            ("unit", NullableStr()), ("scope", NullableStr()), ("stage", NullableStr()),
            ("reasonCode", NullableStr()), ("consumedCount", NullableInt()),
            ("reservedCount", NullableInt()), ("recordedAt", Date()),
            ("ownerDecision", Ref("RuntimeObservationEvidenceLink")),
            ("nativeNoSend", Ref("RuntimeObservationEvidenceLink")),
            ("toolPermission", Ref("RuntimeObservationEvidenceLink")),
            ("toolExecution", Ref("RuntimeObservationEvidenceLink")),
            ("accountedThroughLedgerEventCount", NullableInt()),
            ("softWarningEmitted", NullableBool()), ("hardCapExhausted", NullableBool()),
            ("checkpointId", NullableStr()), ("checkpointRevision", NullableInt()),
            ("checkpointHash", NullableStr()), ("checkpointDecisionStateVersion", NullableInt()),
            ("workPlanId", NullableStr()), ("associationId", NullableStr())),
        ["RuntimeObservationEvidenceLink"] = StrictObj(
            ["state", "reason", "receiptId", "payloadHash", "rangeComplete", "eventCount"],
            ("state", Enum("available", "unknown", "unavailable")), ("reason", NullableStr()),
            ("receiptId", NullableUuid()), ("payloadHash", NullableStr()),
            ("rangeComplete", NullableBool()), ("eventCount", NullableInt())),
        ["RuntimeObservationRegistrationSection"] = StrictObj(["state", "value"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableRef("RuntimeObservationRegistration"))),
        ["RuntimeObservationExecutionSection"] = StrictObj(["state", "value"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableRef("RuntimeObservationExecutionV2"))),
        ["RuntimeObservationCreditGuardSection"] = StrictObj(["state", "value"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableRef("RuntimeObservationCreditGuard"))),
        ["RuntimeObservationDispatchesSection"] = StrictObj(["state", "value"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableRef("RuntimeObservationDispatchCollection"))),
        ["RuntimeObservationToolReservationsSection"] = StrictObj(["state", "value"],
            ("state", Enum("available", "unknown", "unavailable")),
            ("value", NullableRef("RuntimeObservationToolReservationCollection"))),
        ["RuntimeObservationRegistration"] = StrictObj(
            ["runtimeInstanceId", "revision", "state", "expiresAt"],
            ("runtimeInstanceId", Uuid()), ("revision", Int()), ("state", Enum("active", "revoked")),
            ("expiresAt", Date())),
        ["RuntimeObservationCreditGuard"] = StrictObj(
            ["copilotAicFloor", "accountedThroughLedgerEventCount", "ledgerDigest",
                "guardRevision", "softWarningEmitted", "hardCapExhausted", "updatedAt"],
            ("copilotAicFloor", Number()), ("accountedThroughLedgerEventCount", Int()),
            ("ledgerDigest", Str()), ("guardRevision", Int()), ("softWarningEmitted", Bool()),
            ("hardCapExhausted", Bool()), ("updatedAt", Date())),
        ["RuntimeObservationDispatchCollection"] = StrictObj(["items", "truncated"],
            ("items", BoundedArray(Ref("RuntimeObservationDispatch"), 0, 100)),
            ("truncated", Bool())),
        ["RuntimeObservationDispatch"] = StrictObj(
            ["dispatchId", "rootSessionId", "childSessionId", "workPlanId", "associationId",
                "checkpointId", "checkpointRevision", "executionFence", "ownerRevision", "state",
                "reportState", "accountingState", "witnessWatermark", "witnessDigest", "createdAt", "updatedAt"],
            ("dispatchId", Uuid()), ("rootSessionId", Str()), ("childSessionId", Str()),
            ("workPlanId", Str()), ("associationId", Str()), ("checkpointId", Str()),
            ("checkpointRevision", Int()), ("executionFence", Int()), ("ownerRevision", Int()),
            ("state", Str()), ("reportState", NullableStr()), ("accountingState", NullableStr()),
            ("witnessWatermark", NullableInt()), ("witnessDigest", NullableStr()),
            ("createdAt", Date()), ("updatedAt", Date()),
            ("nativeRebind", NullableRef("RuntimeObservationNativeRebind"))),
        ["RuntimeObservationNativeBinding"] = StrictObj(
            ["runtimeInstanceId", "registrationRevision", "executionFence", "checkpointId",
                "checkpointRevision", "sourceHash"],
            ("runtimeInstanceId", Uuid()), ("registrationRevision", Int()), ("executionFence", Int()),
            ("checkpointId", Str()), ("checkpointRevision", Int()), ("sourceHash", Str())),
        ["RuntimeObservationNativeRebind"] = StrictObj(
            ["origin", "effective", "receiptId", "receiptHash", "recoveryOperationId",
                "effectiveRequestHash"],
            ("origin", Ref("RuntimeObservationNativeBinding")),
            ("effective", Ref("RuntimeObservationNativeBinding")),
            ("receiptId", Uuid()), ("receiptHash", Str()), ("recoveryOperationId", Uuid()),
            ("effectiveRequestHash", Str())),
        ["RuntimeObservationToolReservationCollection"] = StrictObj(["items", "truncated"],
            ("items", BoundedArray(Ref("RuntimeObservationToolReservation"), 0, 100)),
            ("truncated", Bool())),
        ["RuntimeObservationToolReservation"] = StrictObj(
            ["eventId", "sessionId", "executionFence", "occurredAt"],
            ("eventId", Uuid()), ("sessionId", Str()), ("executionFence", Int()), ("occurredAt", Date())),
        ["RuntimeObservationExecutionV2"] = StrictObj(
            ["contractVersion", "observation", "checkpointParent"],
            ("contractVersion", Int()), ("observation", Ref("RuntimeObservationExecution")),
            ("checkpointParent", Ref("RuntimeExecutionCheckpointParent"))),
        ["RuntimeObservationExecution"] = StrictObj(
            ["contractVersion", "rootSessionId", "sessionId", "executionFence", "workPlanId",
                "associationId", "checkpointRevision", "checkpointId", "checkpointDecisionStateVersion",
                "currentDecisionStateVersion", "status"],
            ("contractVersion", Int()), ("rootSessionId", Str()), ("sessionId", Str()),
            ("executionFence", Int()), ("workPlanId", Str()), ("associationId", Str()),
            ("checkpointRevision", Int()), ("checkpointId", Str()), ("checkpointDecisionStateVersion", Int()),
            ("currentDecisionStateVersion", Int()), ("status", Enum("Pending", "Running", "Succeeded", "Failed", "Indeterminate")),
            ("pendingDispatch", NullableRef("RuntimeObservationPendingDispatch")),
            ("resultDigest", NullableRef("RuntimeExecutionResultDigest"))),
        ["RuntimeObservationPendingDispatch"] = StrictObj(["messageId"],
            ("messageId", Uuid())),
        ["RuntimeExecutionResultDigest"] = StrictObj(["sha256", "utf8ByteLength"],
            ("sha256", Str()), ("utf8ByteLength", Int())),
        ["RuntimeExecutionCheckpointParent"] = StrictObj(["hasParentMetadata", "parentCheckpointId"],
            ("hasParentMetadata", Bool()), ("parentCheckpointId", NullableStr())),
        // Both sources use one strict item shape. Fields for the other source are present but null.
        ["UserNotification"] = StrictObj(
            ["notificationId", "source", "projectId", "runId", "sessionId", "requestId", "kind", "prompt",
                "createdAt", "gateKind", "stateVersion", "updatedAt", "promotionId", "taskCount"],
            ("notificationId", Str()), ("source", Enum("pendingGate", "backlogPromoted")),
            ("projectId", Str()), ("runId", Str()), ("sessionId", Str()),
            ("requestId", NullableStr()),
            ("kind", Nullable(Enum("awaitingInput", "awaitingPlanApproval", "awaitingApproval",
                "awaitingOutcomeConfirmation"))),
            ("prompt", NullableStr()), ("createdAt", Date()),
            ("gateKind", Nullable(Enum("outcomeConfirmation", "generatedWorkflowConfirmation", "workPlanConfirmation",
                "scopeChangeConfirmation", "question", "approval"))),
            ("stateVersion", NullableInt()), ("updatedAt", Date()),
            ("promotionId", NullableUuid()), ("taskCount", NullableInt())),
        ["UserNotificationPage"] = StrictObj(["items", "count", "nextCursor"],
            ("items", Arr(Ref("UserNotification"))), ("count", Int()), ("nextCursor", NullableStr())),
        ["SessionIdentity"] = Obj(["projectId", "runId", "sessionId"],
            ("projectId", Str()), ("runId", Str()), ("sessionId", Str())),
        ["SessionTreeSnapshot"] = Obj(["rootSessionId", "nodes"],
            ("rootSessionId", Str()), ("nodes", Arr(Ref("SessionTreeNode")))),
        ["SessionTreeNode"] = Obj(["identity", "rootSessionId", "kind", "detached", "lifecycle", "executionFence", "logicalTurnOrdinal", "stateVersion", "createdAt", "archivedAt"],
            ("identity", Ref("SessionIdentity")), ("parentSessionId", NullableStr()), ("rootSessionId", Str()),
            ("kind", Enum("coordinator", "childWork", "scribe", "operatorChat", "childRun")), ("detached", Bool()),
            ("lifecycle", Enum("active", "cancelled", "completed", "archived")), ("executionFence", Int()),
            ("logicalTurnOrdinal", Int()), ("stateVersion", Int()), ("createdAt", Date()), ("archivedAt", NullableDate())),
        ["RuntimeMaterialAcknowledgmentEvidence"] = StrictObj(
            ["eventId", "position", "kind", "contentSha256", "bindingSha256"],
            ("eventId", Uuid()), ("position", Int()), ("kind", Enum("turnContent", "sdkCache")),
            ("contentSha256", Str()), ("bindingSha256", Str())),
        ["RuntimeHostNativeEmptyIntervalEvidence"] = StrictObj(
            ["startCursorSha256", "endCursorSha256", "eventCount", "isComplete"],
            ("startCursorSha256", Str()), ("endCursorSha256", Str()), ("eventCount", Int()),
            ("isComplete", Bool())),
        ["RuntimeHostNativeCallSequenceEvidence"] = StrictObj(
            ["hostProcessId", "hostProcessInstanceId", "runtimeInstanceId", "registrationRevision",
                "sendSequenceBefore", "sendSequenceAfter", "toolEffectSequenceBefore", "toolEffectSequenceAfter"],
            ("hostProcessId", Int()), ("hostProcessInstanceId", Uuid()), ("runtimeInstanceId", Uuid()),
            ("registrationRevision", Int()), ("sendSequenceBefore", Int()), ("sendSequenceAfter", Int()),
            ("toolEffectSequenceBefore", Int()), ("toolEffectSequenceAfter", Int())),
        ["SandboxImageIdentity"] = StrictObj(
            ["digest", "platform", "compressedPullBytes"],
            ("digest", Str()), ("platform", Str()), ("compressedPullBytes", Int())),
        ["RuntimeRootTurnCompletionEvidence"] = StrictObj(
            ["contractVersion", "requestId", "promptSha256", "outputSha256", "runtimeInstanceId",
                "registrationRevision", "registrationSha256", "executionFence", "acceptedSelectionHash",
                "sourceSha256", "sdkSessionSha256", "observeGrantId", "observeGrantRevision",
                "modelSelectionReference", "modelId", "modelSourceMode", "image", "nativeMessageId",
                "nativeTurnStartEventId", "nativeTurnEndEventId", "nativeCompletionReceiptEventId",
                "nativeCompletedAt", "nativeCursorBeforeSha256", "nativeCursorAfterSha256",
                "nativeEventIntervalSha256", "nativeEventCount", "usageEventIds", "successfulToolCount",
                "failedToolCount", "userMaterial", "assistantMaterial", "cacheMaterial",
                "cacheBaselineCursorSha256", "cacheBaselineAfterCursorSha256",
                "cacheBaselineEventCount", "cacheBaselineIsComplete"],
            ("contractVersion", Int()), ("requestId", Uuid()), ("promptSha256", Str()), ("outputSha256", Str()),
            ("runtimeInstanceId", Uuid()), ("registrationRevision", Int()), ("registrationSha256", Str()),
            ("executionFence", Int()), ("acceptedSelectionHash", Str()), ("sourceSha256", Str()),
            ("sdkSessionSha256", Str()), ("observeGrantId", Uuid()), ("observeGrantRevision", Int()),
            ("modelSelectionReference", Str()), ("modelId", Str()), ("modelSourceMode", Str()),
            ("reasoningEffort", NullableStr()), ("maxPromptTokens", NullableInt()),
            ("image", Ref("SandboxImageIdentity")), ("nativeMessageId", Uuid()),
            ("nativeTurnStartEventId", Uuid()), ("nativeTurnEndEventId", Uuid()),
            ("nativeCompletionReceiptEventId", Uuid()), ("nativeCompletedAt", Date()),
            ("nativeCursorBeforeSha256", Str()), ("nativeCursorAfterSha256", Str()),
            ("nativeEventIntervalSha256", Str()), ("nativeEventCount", Int()),
            ("usageEventIds", Arr(Uuid())), ("successfulToolCount", Int()), ("failedToolCount", Int()),
            ("userMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("assistantMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("cacheMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("cacheBaselineCursorSha256", Str()), ("cacheBaselineAfterCursorSha256", Str()),
            ("cacheBaselineEventCount", Int()), ("cacheBaselineIsComplete", Bool())),
        ["RuntimeRootTurnReplayEvidence"] = StrictObj(
            ["contractVersion", "requestId", "previousRuntimeInstanceId", "previousRegistrationRevision",
                "previousRegistrationSha256", "runtimeInstanceId", "registrationRevision",
                "registrationSha256", "executionFence", "acceptedSelectionHash", "promptSha256",
                "outputSha256", "userMaterial", "assistantMaterial", "nativeInterval", "nativeCallSequence"],
            ("contractVersion", Int()), ("requestId", Uuid()), ("previousRuntimeInstanceId", Uuid()),
            ("previousRegistrationRevision", Int()), ("previousRegistrationSha256", Str()),
            ("runtimeInstanceId", Uuid()), ("registrationRevision", Int()), ("registrationSha256", Str()),
            ("executionFence", Int()), ("acceptedSelectionHash", Str()), ("promptSha256", Str()),
            ("outputSha256", Str()), ("userMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("assistantMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("nativeInterval", Ref("RuntimeHostNativeEmptyIntervalEvidence")),
            ("nativeCallSequence", Ref("RuntimeHostNativeCallSequenceEvidence"))),
        ["RuntimeStartupSummary"] = Obj(["state", "step"],
            ("state", Enum("pending", "ready", "blocked", "cleanup_pending", "cleanup_complete")),
            ("step", Str()), ("failureCode", NullableStr()),
            ("p1CoreInvocationId", NullableUuid()), ("p1SetupInvocationId", NullableUuid()),
            ("runtimeInstanceId", NullableUuid()), ("registrationRevision", NullableInt()),
            ("acceptedSelectionHash", NullableStr()), ("executionFence", NullableInt()),
            ("modelSelectionReference", NullableStr()), ("modelSourceMode", NullableStr()),
            ("reasoningEffort", NullableStr()), ("maxPromptTokens", NullableInt()),
            ("imageDigest", NullableStr()), ("imagePlatform", NullableStr()), ("podUid", NullableStr())),
        ["RuntimeChildTurnCompletionReceipt"] = StrictObj(
            ["contractVersion", "requestId", "requestSha256", "promptSha256", "outputSha256",
                "workPlanId", "associationId", "childSessionId", "sdkSessionId", "runtimeInstanceId",
                "registrationRevision", "registrationSha256", "acceptedSelectionHash", "executionFence",
                "sourceSha256", "image", "modelSelectionReference", "modelId", "modelSourceMode",
                "reasoningEffort", "nativeMessageId", "nativeTurnStartEventId", "nativeTurnEndEventId",
                "nativeCompletionReceiptEventId", "nativeCompletedAt", "nativeCursorSha256",
                "nativePayloadSha256", "nativeOwnerRevision", "accountingOwnerRevision", "usageEventIds",
                "userMaterial", "assistantMaterial"],
            ("contractVersion", Int()), ("requestId", Uuid()), ("requestSha256", Str()),
            ("promptSha256", Str()), ("outputSha256", Str()), ("workPlanId", Str()),
            ("associationId", Str()), ("childSessionId", Str()), ("sdkSessionId", Str()),
            ("runtimeInstanceId", Uuid()), ("registrationRevision", Int()), ("registrationSha256", Str()),
            ("acceptedSelectionHash", Str()), ("executionFence", Int()), ("sourceSha256", Str()),
            ("image", Ref("SandboxImageIdentity")), ("modelSelectionReference", Str()),
            ("modelId", Str()), ("modelSourceMode", Str()), ("reasoningEffort", NullableStr()),
            ("nativeMessageId", Uuid()), ("nativeTurnStartEventId", Uuid()),
            ("nativeTurnEndEventId", Uuid()), ("nativeCompletionReceiptEventId", Uuid()),
            ("nativeCompletedAt", Date()), ("nativeCursorSha256", Str()), ("nativePayloadSha256", Str()),
            ("nativeOwnerRevision", Int()), ("accountingOwnerRevision", Int()),
            ("usageEventIds", Arr(Uuid())), ("userMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("assistantMaterial", Ref("RuntimeMaterialAcknowledgmentEvidence")),
            ("workItemBindingSha256", Str())),
        ["RuntimeReplacementRequest"] = StrictObj(
            ["contractVersion", "operationId", "expectedRuntimeInstanceId",
                "expectedRegistrationRevision", "expectedExecutionFence", "expectedAcceptedSelectionHash"],
            ("contractVersion", Int()), ("operationId", Uuid()),
            ("expectedRuntimeInstanceId", Uuid()), ("expectedRegistrationRevision", Int()),
            ("expectedExecutionFence", Int()), ("expectedAcceptedSelectionHash", Str())),
        ["RuntimeReplacementSummary"] = Obj(
            ["contractVersion", "operationId", "state", "step", "previousRuntimeInstanceId",
                "previousRegistrationRevision", "executionFence", "acceptedSelectionHash"],
            ("contractVersion", Int()), ("operationId", Uuid()),
            ("state", Enum("pending", "ready", "blocked", "failed", "cleanup_pending", "cleanup_complete")),
            ("step", Str()), ("failureCode", NullableStr()),
            ("previousRuntimeInstanceId", Uuid()), ("previousRegistrationRevision", Int()),
            ("currentRuntimeInstanceId", NullableUuid()), ("currentRegistrationRevision", NullableInt()),
            ("executionFence", Int()), ("acceptedSelectionHash", Str()),
            ("previousPodUid", NullableStr()), ("currentPodUid", NullableStr()),
            ("workspaceVolumeId", NullableStr()), ("workspaceResourceGeneration", NullableInt()),
            ("workspaceDataGeneration", Nullable(Int())),
            ("recoveryMode", Nullable(Enum("fresh", "nativeCache", "journalRebuild"))),
            ("recoveryCacheMaterial", NullableRef("RuntimeMaterialAcknowledgmentEvidence")),
            ("reconstructionInterval", NullableRef("RuntimeHostNativeEmptyIntervalEvidence")),
            ("reconstructionCallSequence", NullableRef("RuntimeHostNativeCallSequenceEvidence"))),
        ["SessionStatusSnapshot"] = Obj(["identity", "rootSessionId", "kind", "detached", "activity", "lifecycle", "executionFence", "stateVersion", "blockers", "runtimeEffectsState", "runtimeEffectsUnavailableCode", "interruptionIntent", "runExecution"],
            ("identity", Ref("SessionIdentity")), ("parentSessionId", NullableStr()), ("rootSessionId", Str()),
            ("kind", Enum("coordinator", "childWork", "scribe", "operatorChat", "childRun")), ("detached", Bool()),
            ("activity", Enum("busy", "idle", "unknown")), ("activityUnavailableCode", NullableStr()),
            ("lifecycle", Enum("active", "cancelled", "completed", "archived")), ("executionFence", Int()),
            ("stateVersion", Int()), ("blockers", Arr(Ref("SessionStatusBlocker"))),
            ("runtimeEffectsState", Str()), ("runtimeEffectsUnavailableCode", Str()),
            ("runtimeStartup", Nullable(Ref("RuntimeStartupSummary"))),
            ("executionRecovery", Nullable(Ref("MafExecutionRecoverySnapshot"))),
            ("checkpointRecovery", NullableRef("CheckpointRecoveryStatus")),
            ("interruptionIntent", Ref("SessionInterruptionIntentSnapshot")), ("runExecution", Ref("OwnerRunExecutionSnapshot"))),
        ["MafExecutionRecoverySnapshot"] = Obj(
            ["state", "currentDecisionStateVersion", "steps", "pendingChildDispatches",
                "platformGateOperations", "failedDependencyIds"],
            ("state", Enum("available", "unavailable")), ("unavailableCode", NullableStr()),
            ("checkpointId", NullableStr()), ("checkpointRevision", NullableInt()),
            ("workPlanId", NullableStr()), ("checkpointDecisionStateVersion", NullableInt()),
            ("currentDecisionStateVersion", Int()), ("steps", Arr(Ref("MafExecutionRecoveryStepSnapshot"))),
            ("pendingChildDispatches", Arr(Ref("MafExecutionRecoveryPendingDispatchSnapshot"))),
            ("platformGateOperations", Arr(Ref("MafExecutionRecoveryPlatformOperationSnapshot"))),
            ("failedDependencyIds", Arr(Str())), ("pendingGate", Nullable(Ref("SessionStatusBlocker")))),
        ["MafExecutionRecoveryStepSnapshot"] = Obj(
            ["stepId", "checkpointStatus"],
            ("stepId", Str()), ("workItemId", NullableStr()), ("associationId", NullableStr()),
            ("checkpointStatus", Enum("pending", "running", "succeeded", "failed", "indeterminate")),
            ("readiness", Nullable(Enum(
                "dependencyReady", "blockedByDecisionGate", "blockedByFailedDependency", "waitingOnDependencies"))),
            ("effectRecoveryState", Nullable(Enum(
                "mayRepeat", "indeterminate", "checkpointResultRecorded", "terminalReceiptRecorded",
                "reconcileCommitted", "awaitingApproval")))),
        ["MafExecutionRecoveryPendingDispatchSnapshot"] = Obj(
            ["associationId", "childSessionId", "messageId", "effectRecoveryState"],
            ("associationId", Str()), ("childSessionId", Str()), ("messageId", Uuid()),
            ("effectRecoveryState", Enum("mayRepeat"))),
        ["MafExecutionRecoveryPlatformOperationSnapshot"] = Obj(
            ["stepId", "gate", "operationId", "evidenceState"],
            ("stepId", Str()), ("gate", Enum(
                "buildTest", "openPullRequest", "scribe", "merge", "independentReview", "rubberDuck")),
            ("operationId", Uuid()), ("evidenceState", Enum("intentOnly", "terminalReceiptRecorded", "committedAwaitingReceipt")),
            ("effectRecoveryState", Nullable(Enum("mayRepeat", "reconcileCommitted", "awaitingApproval")))),
        ["SessionStatusBlocker"] = Obj(["kind", "requestId", "choices", "allowsFreeform", "prompt"],
            ("kind", Enum("awaitingInput", "awaitingPlanApproval", "awaitingApproval", "awaitingOutcomeConfirmation")),
            ("requestId", Str()), ("choices", Arr(Str())), ("allowsFreeform", Bool()), ("prompt", NullableStr())),
        ["SessionInterruptionIntentSnapshot"] = Obj(["state"],
            ("state", Enum("none", "requested", "acknowledged")), ("ownerMessageId", NullableUuid()), ("causeCode", NullableStr())),
        ["OwnerRunExecutionSnapshot"] = Obj(["state", "stateVersion"],
            ("state", Str()), ("stateVersion", Int()), ("causeCode", NullableStr()), ("reference", NullableStr())),
        ["RegisteredChild"] = Obj(["identity", "parentSessionId", "pendingRequestId", "executionFence"],
            ("identity", Ref("SessionIdentity")), ("parentSessionId", Str()), ("pendingRequestId", Str()), ("executionFence", Int())),
        ["SpawnedSession"] = Obj(["node", "pendingRequestId", "commandId", "dispatchState"],
            ("node", Ref("SessionTreeNode")), ("pendingRequestId", Str()), ("commandId", Uuid()), ("dispatchState", Str())),
        ["CoordinationSessionForkResult"] = Obj(["commandId", "source", "targetSessionId", "kind", "executionFence", "registrationState", "isDuplicate"],
            ("commandId", Uuid()), ("source", Ref("SessionIdentity")), ("targetSessionId", Str()),
            ("kind", Enum("coordinator", "childWork", "scribe", "operatorChat", "childRun")),
            ("executionFence", Int()), ("registrationState", Enum("registrationPending", "registered", "unregistered")),
            ("node", NullableRef("SessionTreeNode")), ("pendingRequestId", NullableStr()),
            ("lineage", AnyJson()), ("unavailableCode", NullableStr()), ("isDuplicate", Bool())),
        ["CoordinationTreeCommandResult"] = Obj(["commandId", "command", "sourceSessionId", "executionFence", "state"],
            ("commandId", Uuid()), ("command", Str()), ("sourceSessionId", Str()), ("targetSessionId", NullableStr()),
            ("executionFence", Int()), ("state", Str())),
        ["IdleSubscriptionResult"] = Obj(["subscriptionId", "targetSessionId", "subscriberSessionId", "mode", "executionFence", "active", "notificationSourceState"],
            ("subscriptionId", Uuid()), ("targetSessionId", Str()), ("subscriberSessionId", Str()),
            ("mode", Enum("once", "always")), ("executionFence", Int()), ("active", Bool()),
            ("notificationSourceState", Enum("available", "unavailable")), ("notificationSourceUnavailableCode", NullableStr())),
        ["CoordinationMessageResult"] = Obj(["ownerMessageId", "recipientSessionId", "status"],
            ("ownerMessageId", Uuid()), ("recipientSessionId", Str()), ("status", Enum("accepted", "admitted")), ("requestId", NullableStr())),
        ["TurnBoundaryResult"] = Obj(["session", "logicalTurnOrdinal", "stateVersion", "executionState", "pendingWake", "parentNotifications", "runtimeTurnId", "executionFence", "runStateVersion", "isDuplicate"],
            ("session", Ref("SessionIdentity")), ("logicalTurnOrdinal", Int()), ("stateVersion", Int()),
            ("executionState", Str()), ("pendingWake", Bool()), ("presentedMessage", NullableRef("AddressedMessageEnvelope")),
            ("parentNotifications", Arr(Ref("ParentNotification"))), ("runtimeTurnId", Str()),
            ("executionFence", Int()), ("runStateVersion", Int()), ("causeCode", NullableStr()),
            ("reference", NullableStr()), ("operationId", NullableUuid()), ("isDuplicate", Bool())),
        ["ParentNotificationList"] = Arr(Ref("ParentNotification")),
        ["ParentNotification"] = Obj(["notificationId", "parentSessionId", "childSessionId", "messageId", "purpose", "wakesParent", "createdAt"],
            ("notificationId", Uuid()), ("parentSessionId", Str()), ("childSessionId", Str()), ("messageId", Uuid()),
            ("purpose", Enum("progress", "handoff", "needsInput", "error", "steering", "question", "approvalRequest", "proposal")),
            ("wakesParent", Bool()), ("createdAt", Date())),
        ["AddressedMessageEnvelope"] = Obj(["messageId", "sender", "recipient", "threadId", "idempotencyKey", "threadSequence", "senderFence", "recipientFence", "claimFence", "deliveryMode", "purpose", "kind", "payload", "status", "createdAt", "expiresAt", "identity", "provider"],
            ("messageId", Uuid()), ("sender", Ref("SessionIdentity")), ("recipient", Ref("SessionIdentity")),
            ("threadId", Uuid()), ("replyToId", NullableUuid()), ("idempotencyKey", Str()), ("threadSequence", Int()),
            ("senderFence", Int()), ("recipientFence", Int()), ("claimFence", Int()),
            ("deliveryMode", Enum("immediate", "enqueue")),
            ("purpose", Enum("progress", "handoff", "needsInput", "error", "steering", "question", "approvalRequest", "proposal")),
            ("kind", Enum("text", "steering", "question", "approval", "proposal")), ("requestId", NullableStr()),
            ("replyCorrelationId", NullableStr()), ("userQuote", NullableStr()), ("coordinatorInstructions", NullableStr()),
            ("payload", AnyJson()), ("status", Enum("accepted", "claimed", "delivered", "acknowledged", "expired", "undeliverable")),
            ("createdAt", Date()), ("expiresAt", Date()), ("presentedAt", NullableDate()), ("acknowledgedAt", NullableDate()),
            ("failureReason", Nullable(Enum("staleFence", "targetCancelled", "targetCompleted", "recipientUnavailable"))),
            ("identity", Ref("AddressedMessageIdentityMetadata")), ("provider", Ref("AddressedMessageProviderMetadata"))),
        ["AddressedMessageIdentityMetadata"] = Obj(["issuer", "subjectHash", "contractVersion"],
            ("issuer", Str()), ("subjectHash", Str()), ("contractVersion", Int())),
        ["AddressedMessageProviderMetadata"] = Obj(["providerId", "adapterVersion", "optionsSchemaVersion", "optionsRevision", "resourceIdHash", "resourceGeneration", "negotiatedCapabilities"],
            ("providerId", Str()), ("adapterVersion", Str()), ("optionsSchemaVersion", Int()),
            ("optionsRevision", Str()), ("resourceIdHash", Str()), ("resourceGeneration", Int()),
            ("negotiatedCapabilities", Arr(Str()))),
        ["MessageAdmissionReceipt"] = Obj(["ownerMessageId", "messageId", "threadId", "threadSequence", "status", "purpose", "sender", "recipient", "senderFence", "recipientFence"],
            ("ownerMessageId", Uuid()), ("messageId", Uuid()), ("threadId", Uuid()), ("threadSequence", Int()),
            ("status", Enum("accepted", "claimed", "delivered", "acknowledged", "expired", "undeliverable")),
            ("requestId", NullableStr()), ("purpose", Enum("progress", "handoff", "needsInput", "error", "steering", "question", "approvalRequest", "proposal")),
            ("sender", Ref("SessionIdentity")), ("recipient", Ref("SessionIdentity")),
            ("senderFence", Int()), ("recipientFence", Int()), ("claim", NullableJson())),
        ["PolicyEvaluationReceiptView"] = Obj(["receiptId", "issuer", "identity", "evidence", "createdAt"],
            ("receiptId", Uuid()), ("issuer", Str()), ("identity", Ref("SessionIdentity")),
            ("evidence", Ref("PolicyEvaluationSessionPayload")), ("createdAt", Date())),
        ["PolicyEvaluationSessionPayload"] = Obj(["actorId", "tenantId", "stepId", "grantId", "grantRevision", "purpose", "actionId", "outcome", "reasonCode", "fence", "providerId", "adapterVersion", "optionsSchemaVersion", "optionsRevision"],
            ("actorId", Str()), ("tenantId", Str()), ("stepId", Str()), ("grantId", Str()), ("grantRevision", Str()),
            ("purpose", Str()), ("actionId", Str()), ("outcome", Enum("allow", "deny", "error")),
            ("reasonCode", Enum("allowed", "defaultDeny", "noEffectiveGrant", "platformRuleDenied", "projectRuleNarrowed", "staleFence", "providerUnavailable", "evaluationFailed")),
            ("fence", Int()), ("providerId", Str()), ("adapterVersion", Str()), ("optionsSchemaVersion", Int()), ("optionsRevision", Str())),
        ["PolicyEvaluationReceiptAdmissionAcknowledgment"] = Obj(["receiptId", "identity"],
            ("receiptId", Uuid()), ("identity", Ref("SessionIdentity"))),

        ["CreateKnowledgeRecordRequest"] = StrictObj(["kind", "type", "content", "importance", "tags"],
            ("kind", Enum("memory", "proposal", "decision", "sessionContext")), ("type", Str()), ("title", NullableStr()),
            ("content", Str()), ("rationale", NullableStr()), ("importance", Str()), ("tags", Arr(Str()))),
        ["UpdateKnowledgeRecordRequest"] = StrictObj(["expectedRevision", "type", "content", "importance", "tags", "state"],
            ("expectedRevision", Int()), ("type", Str()), ("title", NullableStr()), ("content", Str()),
            ("rationale", NullableStr()), ("importance", Str()), ("tags", Arr(Str())),
            ("state", Enum("pending", "active", "rejected", "archived", "promoted", "superseded")),
            ("reason", NullableStr()), ("supersededByRecordId", NullableUuid())),
        ["RestoreKnowledgeRecordRequest"] = StrictObj(["expectedRevision", "revision"],
            ("expectedRevision", Int()), ("revision", Int()), ("reason", NullableStr())),
        ["ApproveKnowledgeDecisionRequest"] = StrictObj(["expectedRevision"],
            ("expectedRevision", Int()), ("reason", NullableStr())),
        ["PromoteKnowledgeProposalRequest"] = StrictObj(["expectedRevision"], ("expectedRevision", Int())),
        ["RejectKnowledgeProposalRequest"] = StrictObj(["expectedRevision"], ("expectedRevision", Int())),
        ["KnowledgeRecord"] = StrictObj(["recordId", "projectId", "agentId", "kind", "type", "content", "importance", "tags", "state", "trustState", "revision", "revisionId", "createdAt", "updatedAt"],
            ("recordId", Uuid()), ("projectId", Str()), ("agentId", Str()),
            ("kind", Enum("memory", "proposal", "decision", "sessionContext")), ("type", Str()), ("title", NullableStr()),
            ("content", Str()), ("rationale", NullableStr()), ("importance", Str()), ("tags", Arr(Str())),
            ("state", Enum("pending", "active", "rejected", "archived", "promoted", "superseded")),
            ("trustState", Enum("pending", "approved", "rejected", "legacy")), ("revision", Int()), ("revisionId", Uuid()),
            ("previousRevisionId", NullableUuid()), ("sourceRunId", NullableStr()), ("sourceSessionId", NullableStr()),
            ("promotedDecisionId", NullableUuid()), ("createdAt", Date()), ("updatedAt", Date()),
            ("supersededByRecordId", NullableUuid())),
        ["KnowledgeRecordPage"] = StrictObj(["items", "totalCount", "page", "pageSize"],
            ("items", Arr(Ref("KnowledgeRecord"))), ("totalCount", Int()), ("page", Int()), ("pageSize", Int())),
        ["ProjectKnowledgeRecord"] = StrictObj(["accessRunId", "record"],
            ("accessRunId", new
            {
                type = "string",
                description = "Existing run binding that authorizes history reads; not record provenance."
            }),
            ("record", Ref("KnowledgeRecord"))),
        ["ProjectKnowledgeRecordPage"] = StrictObj(["items", "totalCount", "page", "pageSize"],
            ("items", Arr(Ref("ProjectKnowledgeRecord"))), ("totalCount", Int()),
            ("page", Int()), ("pageSize", Int())),
        ["ProjectAgentHistoryEntry"] = StrictObj(
            ["recordId", "type", "content", "updatedAt"],
            ("recordId", Uuid()), ("type", Str()), ("title", NullableStr()),
            ("content", Str()), ("updatedAt", Date())),
        ["ProjectAgentHistoryResponse"] = StrictObj(["projectId", "agentId", "items"],
            ("projectId", Str()), ("agentId", Str()),
            ("items", new
            {
                type = "array",
                items = Ref("ProjectAgentHistoryEntry"),
                maxItems = ProjectAgentHistoryContract.MaximumItems
            })),
        ["KnowledgeRecordRevision"] = StrictObj(["recordId", "revision", "revisionId", "kind", "type", "content", "importance", "tags", "state", "trustState", "reason", "createdAt"],
            ("recordId", Uuid()), ("revision", Int()), ("revisionId", Uuid()), ("previousRevisionId", NullableUuid()),
            ("kind", Enum("memory", "proposal", "decision", "sessionContext")), ("type", Str()), ("title", NullableStr()),
            ("content", Str()), ("rationale", NullableStr()), ("importance", Str()), ("tags", Arr(Str())),
            ("state", Enum("pending", "active", "rejected", "archived", "promoted", "superseded")),
            ("trustState", Enum("pending", "approved", "rejected", "legacy")), ("reason", NullableStr()),
            ("createdAt", Date()), ("supersededByRecordId", NullableUuid()),
            ("sourceRunId", NullableStr()), ("sourceSessionId", NullableStr()),
            ("actorFingerprint", NullableStr()), ("changeKind", NullableStr())),
        ["KnowledgeRecordRevisionPage"] = StrictObj(["items", "totalCount", "page", "pageSize"],
            ("items", Arr(Ref("KnowledgeRecordRevision"))), ("totalCount", Int()), ("page", Int()), ("pageSize", Int())),
        ["KnowledgeRecordWriteResult"] = StrictObj(["status", "isDuplicate"],
            ("status", Enum("created", "updated", "notFound", "stale", "idempotencyConflict", "invalidState",
                "invalidReplacement", "replacementCycle")),
            ("record", NullableRef("KnowledgeRecord")), ("currentRevision", NullableInt()), ("isDuplicate", Bool())),
        ["KnowledgeProposalPromotionResult"] = StrictObj(["status", "isDuplicate"],
            ("status", Enum("created", "updated", "notFound", "stale", "idempotencyConflict", "invalidState",
                "invalidReplacement", "replacementCycle")),
            ("proposal", NullableRef("KnowledgeRecord")), ("decision", NullableRef("KnowledgeRecord")),
            ("outboxEventId", NullableUuid()), ("isDuplicate", Bool()), ("currentRevision", NullableInt()),
            ("delivery", NullableStr()), ("deliveryCode", NullableStr()), ("requiredAudienceSubject", NullableStr()),
            ("requiredAudience", NullableStr()), ("deliveryAcknowledgment", NullableJson())),
        ["KnowledgeRecordTransferBundle"] = StrictObj(
            ["format", "schemaVersion", "projectId", "agentId", "records"],
            ("format", Const(KnowledgeRecordTransferContract.Format)),
            ("schemaVersion", new { type = "integer", @const = KnowledgeRecordTransferContract.SchemaVersion }),
            ("projectId", Str()), ("agentId", Str()),
            ("records", BoundedArray(Ref("KnowledgeRecordTransferEntry"), 1,
                KnowledgeRecordTransferContract.MaximumRecords))),
        ["KnowledgeRecordTransferEntry"] = StrictObj(["record", "revisions"],
            ("record", Ref("KnowledgeRecord")),
            ("revisions", BoundedArray(Ref("KnowledgeRecordRevision"), 1,
                KnowledgeRecordTransferContract.MaximumRevisions))),
        ["KnowledgeRecordImportResult"] = StrictObj(["records", "isDuplicate"],
            ("records", BoundedArray(Ref("KnowledgeRecord"), 1, KnowledgeRecordTransferContract.MaximumRecords)),
            ("isDuplicate", Bool())),
        ["MemoryContextCompilation"] = Obj(["omittedMemoryCount", "omittedSessionCount", "omissionCauses", "revisionReferences"],
            ("text", NullableStr()), ("omittedMemoryCount", Int()), ("omittedSessionCount", Int()),
            ("omissionCauses", Arr(Str())), ("revisionReferences", Arr(Ref("KnowledgeRevisionReference")))),
        ["KnowledgeRevisionReference"] = Obj(["kind", "recordId", "revision", "revisionId"],
            ("kind", Str()), ("recordId", Uuid()), ("revision", Int()), ("revisionId", Uuid())),

        ["SessionTurnContent"] = Obj(["eventId", "identity", "text"],
            ("eventId", Uuid()), ("identity", Ref("SessionIdentity")), ("text", Str())),
        ["SessionEventPage"] = Obj(["events", "nextCursor", "hasMore"],
            ("events", Arr(Ref("SessionEventEnvelope"))), ("nextCursor", NullableStr()), ("hasMore", Bool())),
        ["SessionEventEnvelope"] = Obj(["schemaVersion", "eventVersion", "eventId", "identity", "position", "occurredAt", "kind", "payload", "objectReferences"],
            ("schemaVersion", Int()), ("eventVersion", Int()), ("eventId", Uuid()), ("identity", Ref("SessionIdentity")),
            ("position", Int()), ("occurredAt", Date()),
            ("kind", Enum("turn", "toolCall", "policyEvaluation", "decisionAccepted", "effectAccepted", "artifactReference", "cacheReference", "addressedMessage", "runtimeConfiguration")),
            ("payload", Ref("SessionEventPayload")), ("objectReferences", Arr(Ref("StoredSessionObjectReference")))),
        ["SessionEventPayload"] = new Dictionary<string, object>
        {
            ["oneOf"] = new[]
            {
                Ref("TurnSessionPayload"), Ref("ToolCallSessionPayload"), Ref("PolicyEvaluationSessionPayload"),
                Ref("AcceptedDecisionSessionPayload"), Ref("AcceptedEffectSessionPayload"), Ref("ArtifactReferenceSessionPayload"),
                Ref("CacheReferenceSessionPayload"), Ref("AddressedMessageSessionPayload"),
                Ref("RuntimeConfigurationSessionPayload"),
            },
        },
        ["TurnSessionPayload"] = Obj(["kind", "role", "content"], ("kind", Const("turn")), ("role", Str()), ("content", Ref("SessionObjectReference"))),
        ["ToolCallSessionPayload"] = Obj(["kind", "callId", "toolName", "state"], ("kind", Const("tool_call")), ("callId", Str()),
            ("toolName", Str()), ("state", Str()), ("arguments", NullableRef("SessionObjectReference")), ("result", NullableRef("SessionObjectReference"))),
        ["AcceptedDecisionSessionPayload"] = Obj(["kind", "decisionId", "decisionType", "selectedOption", "acceptedEffectIds"],
            ("kind", Const("decision_accepted")), ("decisionId", Str()), ("decisionType", Str()), ("selectedOption", Str()),
            ("rationale", NullableRef("SessionObjectReference")), ("acceptedEffectIds", Arr(Str()))),
        ["AcceptedEffectSessionPayload"] = Obj(["kind", "effectId", "effectType", "receipt"],
            ("kind", Const("effect_accepted")), ("effectId", Str()), ("effectType", Str()),
            ("receipt", NullableRef("SessionObjectReference"))),
        ["ArtifactReferenceSessionPayload"] = Obj(["kind", "artifact"], ("kind", Const("artifact_reference")), ("artifact", Ref("SessionObjectReference"))),
        ["CacheReferenceSessionPayload"] = Obj(["kind", "cache", "runtimeVersion", "bindingId"],
            ("kind", Const("cache_reference")), ("cache", Ref("SessionObjectReference")), ("runtimeVersion", Str()), ("bindingId", Str())),
        ["RuntimeConfigurationSessionPayload"] = Obj(["kind", "configuration"],
            ("kind", Const("runtime_configuration")),
            ("configuration", new Dictionary<string, object> { ["type"] = "null" })),
        ["AddressedMessageSessionPayload"] = Obj(["kind", "messageId", "sender", "recipient", "threadId", "threadSequence", "purpose"],
            ("kind", Const("addressed_message")), ("messageId", Uuid()), ("sender", Ref("SessionIdentity")),
            ("recipient", Ref("SessionIdentity")), ("threadId", Uuid()), ("threadSequence", Int()),
            ("purpose", Enum("progress", "handoff", "needsInput", "error", "steering", "question", "approvalRequest", "proposal"))),
        ["SessionObjectReference"] = Obj(["key", "purpose"], ("key", Str()), ("purpose", Str()), ("byteLength", NullableInt())),
        ["StoredSessionObjectReference"] = Obj(["reference", "retention"],
            ("reference", Ref("SessionObjectReference")), ("retention", Obj(["ownerId", "retainUntil"], ("ownerId", Str()), ("retainUntil", Date())))),
        ["UsageRunTotals"] = Obj(["tenantId", "projectId", "runId", "events", "isFullyPriced", "agents", "amounts"],
            ("tenantId", Str()), ("projectId", Str()), ("runId", Str()), ("events", Int()), ("isFullyPriced", Bool()),
            ("agents", Arr(Ref("UsageAgentTotals"))), ("amounts", Arr(Ref("UsageAmountTotal")))),
        ["UsageAgentTotals"] = Obj(["agentId", "events", "requestCount", "inputTokens", "outputTokens", "cachedTokens", "reasoningTokens", "durationMilliseconds", "isFullyPriced", "amounts"],
            ("agentId", Str()), ("events", Int()), ("isFullyPriced", Bool()), ("amounts", Arr(Ref("UsageAmountTotal"))),
            ("requestCount", NullableInt()), ("inputTokens", NullableInt()), ("outputTokens", NullableInt()),
            ("cachedTokens", NullableInt()), ("reasoningTokens", NullableInt()), ("durationMilliseconds", NullableNumber()),
            ("cacheWriteTokens", NullableInt())),
        ["UsageAmountTotal"] = Obj(["meterSource", "unit", "amount", "pricedEvents", "unpricedEvents"],
            ("meterSource", Str()), ("unit", Str()), ("amount", Number()), ("pricedEvents", Int()), ("unpricedEvents", Int())),
        ["RemoteMcpConnectionDirectoryPage"] = Obj(["connections", "nextConnectionId"],
            ("connections", Arr(Ref("RemoteMcpConnectionDirectoryEntry"))), ("nextConnectionId", Nullable(Uuid()))),
        ["RemoteMcpConnectionDirectoryEntry"] = Obj(
            ["connectionId", "displayName", "endpointUri", "resourceUri", "authenticationMode", "transportProfile",
                "state", "rowRevision", "configurationRevision", "configurationSha256", "identityBound",
                "registryServerName", "registryExactVersion", "discoveryRevision", "catalogSha256", "toolCount"],
            ("connectionId", Uuid()), ("displayName", Str()), ("endpointUri", Str()), ("resourceUri", NullableStr()),
            ("authenticationMode", Enum("none", "delegatedOAuth")),
            ("transportProfile", Enum("streamableHttp20250618")),
            ("state", Enum("draft", "enabled", "disabled", "removed")),
            ("rowRevision", Int()), ("configurationRevision", Int()), ("configurationSha256", Str()),
            ("identityBound", Bool()), ("registryServerName", NullableStr()), ("registryExactVersion", NullableStr()),
            ("discoveryRevision", NullableInt()), ("catalogSha256", NullableStr()), ("toolCount", Int())),
        ["EnvironmentApiError"] = StrictObj(["code"],
            ("code", Str()), ("message", NullableStr()),
            ("transitionState", Nullable(EnvironmentEnum("Reserved", "Completed", "ReconciliationRequired", "Reconciled", "Failed", "Stale")))),
        ["EnvironmentApiErrorOrProblem"] = new { oneOf = new[] { Ref("EnvironmentApiError"), Ref("Problem") } },
        ["EnvironmentRecoveryPageRun"] = StrictObj(["items", "nextCursor", "hasMore"],
            ("items", Arr(Ref("EnvironmentRunSummary"))), ("nextCursor", NullableStr()), ("hasMore", Bool())),
        ["EnvironmentRunSummary"] = StrictObj(
            ["projectId", "runId", "environmentId", "lifecycleGeneration", "lifecycleState",
                "networkPolicyGeneration", "networkPolicyState", "sandboxOperationId", "sandboxState",
                "hasUnresolvedCleanup"],
            ("projectId", Str()), ("runId", Str()), ("environmentId", Str()),
            ("lifecycleGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("lifecycleState", EnvironmentEnum("Active", "Released")),
            ("networkPolicyGeneration", Nullable(new { type = "integer", format = "int64", minimum = 1 })),
            ("networkPolicyState", NullableStr()), ("sandboxOperationId", NullableUuid()),
            ("sandboxState", NullableStr()), ("hasUnresolvedCleanup", Bool())),
        ["EnvironmentLifecycleSnapshot"] = StrictObj(["fence", "state"],
            ("fence", Ref("EnvironmentGenerationFence")), ("state", EnvironmentEnum("Active", "Released"))),
        ["EnvironmentOwnerIdentity"] = StrictObj(["tenantId", "projectId", "runId", "environmentId"],
            ("tenantId", Str()), ("projectId", Str()), ("runId", Str()), ("environmentId", Str())),
        ["EnvironmentGenerationFence"] = StrictObj(["owner", "lifecycleGeneration"],
            ("owner", Ref("EnvironmentOwnerIdentity")),
            ("lifecycleGeneration", new { type = "integer", format = "int64", minimum = 1 })),
        ["EnvironmentRecoveryPageWorkspaceVolume"] = StrictObj(["items", "nextCursor", "hasMore"],
            ("items", Arr(Ref("EnvironmentWorkspaceVolumeStatus"))), ("nextCursor", NullableStr()), ("hasMore", Bool())),
        ["EnvironmentWorkspaceVolumeStatus"] = StrictObj(
            ["projectId", "runId", "environmentId", "volumeId", "lifecycleGeneration", "transitionRevision",
                "resourceGeneration", "dataGeneration", "phase", "lastOperation", "bindingMode",
                "effectiveReclaimPolicy", "ownerDeletionPolicy", "resource", "providerPin", "pendingTransition"],
            ("projectId", Str()), ("runId", Str()), ("environmentId", Str()), ("volumeId", Str()),
            ("lifecycleGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("transitionRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("dataGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("phase", EnvironmentEnum("Requested", "Ready", "Bound", "Attached", "Released")),
            ("lastOperation", EnvironmentEnum("Create", "Provision", "Replace", "Bind", "Unbind", "Attach", "Detach", "Flush", "Release")),
            ("bindingMode", EnvironmentEnum("Environment", "Shared")),
            ("effectiveReclaimPolicy", EnvironmentEnum("Delete", "Retain")),
            ("ownerDeletionPolicy", EnvironmentEnum("Delete", "Retain", "Unbind")),
            ("resource", NullableRef("EnvironmentProviderResourceRef")),
            ("providerPin", NullableRef("EnvironmentWorkspaceVolumeProviderPin")),
            ("pendingTransition", NullableRef("EnvironmentWorkspaceVolumeRetryDescriptor"))),
        ["EnvironmentProviderResourceRef"] = StrictObj(["seam", "providerId", "resourceId", "generation"],
            ("seam", Str()), ("providerId", Str()), ("resourceId", Str()),
            ("generation", new { type = "integer", format = "int64", minimum = 0 })),
        ["EnvironmentWorkspaceVolumeProviderPin"] = StrictObj(
            ["providerId", "adapterVersion", "optionsSchemaVersion", "optionsRevision"],
            ("providerId", Str()), ("adapterVersion", Str()),
            ("optionsSchemaVersion", new { type = "integer", minimum = 1 }), ("optionsRevision", Str())),
        ["EnvironmentWorkspaceVolumeRetryDescriptor"] = StrictObj(
            ["operationId", "operation", "idempotencyKey", "expectedTransitionRevision",
                "expectedResourceGeneration", "expectedDataGeneration"],
            ("operationId", Uuid()),
            ("operation", EnvironmentEnum("Create", "Provision", "Replace", "Bind", "Unbind", "Attach", "Detach", "Flush", "Release")),
            ("idempotencyKey", new
            {
                type = "string",
                minLength = 1,
                maxLength = 128,
                pattern = @"^(?=.*\S)[^\u0000-\u001F\u007F-\u009F]+$",
            }),
            ("expectedTransitionRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedResourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedDataGeneration", new { type = "integer", format = "int64", minimum = 0 })),
        ["EnvironmentWorkspaceVolumeTransitionRequest"] = StrictObj(
            ["expectedTransitionRevision", "expectedResourceGeneration", "expectedDataGeneration", "idempotencyKey"],
            ("expectedTransitionRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedResourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedDataGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("idempotencyKey", new
            {
                type = "string",
                minLength = 1,
                maxLength = 128,
                pattern = @"^(?=.*\S)[^\u0000-\u001F\u007F-\u009F]+$",
            })),
        ["EnvironmentWorkspaceVolumeTransitionStatus"] = StrictObj(
            ["operationId", "volumeId", "expectedTransitionRevision", "expectedResourceGeneration",
                "expectedDataGeneration", "targetTransitionRevision", "targetResourceGeneration",
                "targetDataGeneration", "targetPhase", "operation", "state", "replayed", "fromResource", "toResource"],
            ("operationId", Uuid()), ("volumeId", Str()),
            ("expectedTransitionRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedResourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("expectedDataGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("targetTransitionRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("targetResourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("targetDataGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("targetPhase", EnvironmentEnum("Requested", "Ready", "Bound", "Attached", "Released")),
            ("operation", EnvironmentEnum("Create", "Provision", "Replace", "Bind", "Unbind", "Attach", "Detach", "Flush", "Release")),
            ("state", EnvironmentEnum("Reserved", "Completed", "ReconciliationRequired", "Reconciled", "Failed", "Stale")),
            ("replayed", Bool()), ("fromResource", NullableRef("EnvironmentProviderResourceRef")),
            ("toResource", NullableRef("EnvironmentProviderResourceRef"))),
        ["EnvironmentWorkspaceVolumeCleanupStatus"] = StrictObj(
            ["workId", "sourceReplaceOperationId", "volumeId", "resourceGeneration", "state",
                "leaseRevision", "leaseExpiresAt"],
            ("workId", Uuid()), ("sourceReplaceOperationId", Uuid()), ("volumeId", Str()),
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("state", EnvironmentEnum("Pending", "Leased", "Blocked", "Completed")),
            ("leaseRevision", new { type = "integer", format = "int64", minimum = 0 }),
            ("leaseExpiresAt", NullableDate())),
        ["EnvironmentWorkspaceVolumeMutationStatus"] = StrictObj(
            ["reservation", "completion", "currentVolume", "pendingTransition", "cleanup", "cleanupPending"],
            ("reservation", Ref("EnvironmentWorkspaceVolumeTransitionStatus")),
            ("completion", NullableRef("EnvironmentWorkspaceVolumeTransitionStatus")),
            ("currentVolume", NullableRef("EnvironmentWorkspaceVolumeStatus")),
            ("pendingTransition", NullableRef("EnvironmentWorkspaceVolumeRetryDescriptor")),
            ("cleanup", NullableRef("EnvironmentWorkspaceVolumeCleanupStatus")),
            ("cleanupPending", Bool())),
        ["EnvironmentSandboxProvisionRequest"] = StrictObj(
            ["volumeId", "volumeResourceGeneration", "dataGeneration", "mountPath", "readOnly",
                "networkPolicyGeneration", "idempotencyKey"],
            ("volumeId", Str()),
            ("volumeResourceGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("dataGeneration", new { type = "integer", format = "int64", minimum = 0 }),
            ("mountPath", Str()), ("readOnly", Bool()),
            ("networkPolicyGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("idempotencyKey", new
            {
                type = "string",
                minLength = 1,
                maxLength = 128,
                pattern = @"^(?=.*\S)[^\u0000-\u001F\u007F-\u009F]+$",
            })),
        ["EnvironmentSandboxAbandonRequest"] = StrictObj(
            ["resourceGeneration", "providerFencingGeneration", "idempotencyKey"],
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("providerFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("idempotencyKey", new
            {
                type = "string",
                minLength = 1,
                maxLength = 128,
                pattern = @"^(?=.*\S)[^\u0000-\u001F\u007F-\u009F]+$",
            })),
        ["EnvironmentSandboxResult"] = StrictObj(
            ["operationId", "state", "resourceGeneration", "providerFencingGeneration",
                "currentFencingGeneration", "resource", "endpoint", "placement", "startupPhases",
                "retirementReason", "observation", "readyForDispatch"],
            ("operationId", Uuid()),
            ("state", EnvironmentEnum("Provisioning", "Active", "Releasing", "Released", "ReconciliationRequired", "Failed")),
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("providerFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("currentFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("resource", NullableRef("EnvironmentProviderResourceRef")),
            ("endpoint", NullableRef("EnvironmentSandboxEndpointReference")),
            ("placement", NullableRef("EnvironmentSandboxPlacementReference")),
            ("startupPhases", Arr(Ref("EnvironmentSandboxStartupPhaseObservation"))),
            ("retirementReason", NullableStr()), ("observation", NullableRef("EnvironmentSandboxObservationSummary")),
            ("readyForDispatch", Bool())),
        ["EnvironmentSandboxEndpointReference"] = StrictObj(["value"], ("value", Uuid())),
        ["EnvironmentSandboxPlacementReference"] = StrictObj(["value"], ("value", Str())),
        ["EnvironmentSandboxStartupPhaseObservation"] = StrictObj(
            ["phase", "contractVersion", "observedAt", "imageDigest", "compressedPullBytes"],
            ("phase", EnvironmentEnum("Scheduled", "ImageReady", "Started", "Configured", "Ready")),
            ("contractVersion", new { type = "integer", minimum = 1 }),
            ("observedAt", Date()), ("imageDigest", NullableStr()),
            ("compressedPullBytes", Nullable(new { type = "integer", format = "int64", minimum = 1 }))),
        ["EnvironmentSandboxObservationSummary"] = StrictObj(
            ["resource", "state", "fencingGeneration", "vmIsolationVerified",
                "workspaceAttachmentVerified", "verifiedNetworkGeneration", "startupPhases",
                "terminalEvidence", "startupFailure"],
            ("resource", Ref("EnvironmentProviderResourceRef")),
            ("state", EnvironmentEnum("Pending", "Ready", "Failed", "Finished", "Absent")),
            ("fencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("vmIsolationVerified", Bool()), ("workspaceAttachmentVerified", Bool()),
            ("verifiedNetworkGeneration", Nullable(new { type = "integer", format = "int64", minimum = 1 })),
            ("startupPhases", Arr(Ref("EnvironmentSandboxStartupPhaseObservation"))),
            ("terminalEvidence", NullableRef("EnvironmentSandboxTerminalEvidence")),
            ("startupFailure", NullableRef("EnvironmentSandboxStartupBudgetFailure"))),
        ["EnvironmentSandboxTerminalEvidence"] = StrictObj(
            ["contractVersion", "claimUid", "sandboxUid", "fencingGeneration",
                "sandboxObservedGeneration", "reason", "observedAt"],
            ("contractVersion", new { type = "integer", minimum = 1 }),
            ("claimUid", Str()), ("sandboxUid", Str()),
            ("fencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("sandboxObservedGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("reason", EnvironmentEnum("PodSucceeded", "PodFailed")), ("observedAt", Date())),
        ["EnvironmentSandboxStartupBudgetFailure"] = StrictObj(
            ["kind", "phase", "budgetSeconds", "deadline", "observedAt"],
            ("kind", EnvironmentEnum("PhaseExceeded", "TotalExceeded")),
            ("phase", EnvironmentEnum("Scheduled", "ImageReady", "Started", "Configured", "Ready")),
            ("budgetSeconds", new { type = "integer", minimum = 1 }),
            ("deadline", Date()), ("observedAt", Date())),
        ["SandboxProviderAttemptReadResponse"] = StrictObj(
            ["contractVersion", "currentFence", "operationId", "attempts"],
            ("contractVersion", new { type = "integer", minimum = 1 }),
            ("currentFence", Ref("EnvironmentGenerationFence")), ("operationId", Uuid()),
            ("attempts", Arr(Ref("SandboxProviderAttemptReceipt")))),
        ["SandboxProviderAttemptReceipt"] = StrictObj(
            ["contractVersion", "attemptId", "operationId", "lifecycleGeneration",
                "resourceGeneration", "providerFencingGeneration", "effectKind", "state",
                "requestFingerprint", "lateResourceFingerprint", "failureCode", "startedAt",
                "outcomeRecordedAt", "resolvedAt"],
            ("contractVersion", new { type = "integer", minimum = 1 }),
            ("attemptId", Uuid()), ("operationId", Uuid()),
            ("lifecycleGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("providerFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("effectKind", EnvironmentEnum(
                "Provision", "Release", "PartialRelease", "LateResourceRelease", "LegacyUnknown")),
            ("state", EnvironmentEnum("InProgress", "ResultRecorded", "FailedNoEffect", "Unknown", "Completed", "LegacyUnknown")),
            ("requestFingerprint", Str()), ("lateResourceFingerprint", NullableStr()),
            ("failureCode", NullableStr()), ("startedAt", Date()),
            ("outcomeRecordedAt", NullableDate()), ("resolvedAt", NullableDate())),
        ["SandboxLateResourceCleanupReadResponse"] = StrictObj(
            ["contractVersion", "currentFence", "items", "hasMore"],
            ("contractVersion", new { type = "integer", minimum = 1 }),
            ("currentFence", Ref("EnvironmentGenerationFence")),
            ("items", Arr(Ref("SandboxLateResourceCleanupReadItem"))), ("hasMore", Bool())),
        ["SandboxLateResourceCleanupReadItem"] = StrictObj(
            ["sourceFence", "operationId", "resourceGeneration", "providerFencingGeneration",
                "currentFencingGeneration", "resourceFingerprint", "resource", "provisionAttempt",
                "releaseAttempt", "createdAt", "updatedAt", "claimExpiresAt", "releaseReceipt",
                "providerObservation"],
            ("sourceFence", Ref("EnvironmentGenerationFence")), ("operationId", Uuid()),
            ("resourceGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("providerFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("currentFencingGeneration", new { type = "integer", format = "int64", minimum = 1 }),
            ("resourceFingerprint", Str()), ("resource", Ref("EnvironmentProviderResourceRef")),
            ("provisionAttempt", NullableRef("SandboxProviderAttemptReceipt")),
            ("releaseAttempt", NullableRef("SandboxProviderAttemptReceipt")),
            ("createdAt", Date()), ("updatedAt", Date()), ("claimExpiresAt", NullableDate()),
            ("releaseReceipt", NullableRef("EnvironmentSandboxReleaseReceipt")),
            ("providerObservation", NullableRef("EnvironmentSandboxObservationSummary"))),
        ["EnvironmentSandboxReleaseReceipt"] = StrictObj(
            ["resource", "idempotencyKey", "disposition"],
            ("resource", Ref("EnvironmentProviderResourceRef")),
            ("idempotencyKey", Str()), ("disposition", EnvironmentEnum("Released", "KnownOwnedAbsent"))),
    };

    private static object Obj(
        string[] required,
        params (string Name, object Schema)[] properties) =>
        new Dictionary<string, object>
        {
            ["type"] = "object",
            ["required"] = required,
            ["properties"] = properties.ToDictionary(property => property.Name, property => property.Schema, StringComparer.Ordinal),
        };

    private static object StrictObj(
        string[] required,
        params (string Name, object Schema)[] properties) =>
        new Dictionary<string, object>
        {
            ["type"] = "object",
            ["required"] = required,
            ["properties"] = properties.ToDictionary(
                property => property.Name, property => property.Schema, StringComparer.Ordinal),
            ["additionalProperties"] = false,
        };

    private static object WithReferencePin(object schema)
    {
        ((Dictionary<string, object>)schema)["dependentRequired"] = new Dictionary<string, string[]>
        {
            ["reference"] = ["targetInstallationId"],
            ["targetInstallationId"] = ["reference"],
        };
        return schema;
    }

    private static object WithRateCardPair(object schema)
    {
        var dictionary = (Dictionary<string, object>)schema;
        var dependencies = dictionary.TryGetValue("dependentRequired", out var existing)
            ? new Dictionary<string, string[]>(
                (Dictionary<string, string[]>)existing, StringComparer.Ordinal)
            : new Dictionary<string, string[]>(StringComparer.Ordinal);
        dependencies["rate_card_id"] = ["rate_card_version"];
        dependencies["rate_card_version"] = ["rate_card_id"];
        dictionary["dependentRequired"] = dependencies;
        return schema;
    }

    private static object Ref(string name) =>
        new Dictionary<string, string> { ["$ref"] = "#/components/schemas/" + name };

    private static object Str() => new { type = "string" };
    private static object Int() => new { type = "integer", format = "int64" };
    private static object Number() => new { type = "number" };
    private static object Bool() => new { type = "boolean" };
    private static object Base64Bytes() => new { type = "string", contentEncoding = "base64" };
    private static object ByteValue() => new { type = "integer", minimum = 0, maximum = 255 };
    private static object Uuid() => new { type = "string", format = "uuid" };
    private static object Date() => new { type = "string", format = "date-time" };
    private static object EnvironmentEnum(params string[] values) =>
        Enum(values.Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray());
    private static object Enum(params string[] values) => new { type = "string", @enum = values };
    private static object Const(string value) => new { type = "string", @const = value };
    private static object Arr(object items) => new { type = "array", items };
    private static object BoundedArray(object items, int minItems, int maxItems) =>
        new Dictionary<string, object>
        {
            ["type"] = "array",
            ["items"] = items,
            ["minItems"] = minItems,
            ["maxItems"] = maxItems,
        };
    private static object AnyJson() => new Dictionary<string, object>();
    private static object NullableJson() => new Dictionary<string, object>();
    private static object Nullable(object schema) =>
        new Dictionary<string, object>
        {
            ["anyOf"] = new object[] { schema, new Dictionary<string, string> { ["type"] = "null" } },
        };
    private static object NullableRef(string name) => Nullable(Ref(name));
    private static object NullableStr() => Nullable(Str());
    private static object NullableInt() => Nullable(Int());
    private static object NullableNumber() => Nullable(Number());
    private static object NullableBool() => Nullable(Bool());
    private static object NullableDate() => Nullable(Date());
    private static object NullableUuid() => Nullable(Uuid());
    private static object EnumOrNull(params string[] values) => Nullable(Enum(values));
    private static object ProviderSeamSchema() =>
        Enum("sessions", "snapshots", "sandbox", "storage", "memory", "policy", "guardrails",
            "networkPolicy", "cost", "applicationHosting", "secrets", "sourceControl", "telemetry",
            "messaging", "objectStore");

    private static string NormalizePath(string path) =>
        PathParameterRegex().Replace(
            path,
            match => "{" + match.Groups["name"].Value + "}");

    [GeneratedRegex(
        @"\{(?<catchAll>\*{1,2})?(?<name>[A-Za-z][A-Za-z0-9]*)(?::(?<constraint>[^}]+))?\}",
        RegexOptions.CultureInvariant)]
    private static partial Regex PathParameterRegex();
}
