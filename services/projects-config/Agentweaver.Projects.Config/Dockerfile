# syntax=docker/dockerfile:1.6
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.401-noble@sha256:e70cdb7f80b0348f5cb85f19a8f670fca061f033d57eed12fa003d58b0e06317 AS build
WORKDIR /src
ENV TMPDIR=/src TEMP=/src TMP=/src
COPY Directory.Build.props global.json NuGet.Config ./
COPY eng/acs/ eng/acs/
COPY scripts/azure/lib/p1-postgres-plan.json scripts/azure/lib/p1-postgres-plan.json
COPY packages/ packages/
COPY services/projects-config/ services/projects-config/
COPY tests/Agentweaver.Acs.ImageProbe/ tests/Agentweaver.Acs.ImageProbe/
RUN dotnet restore services/projects-config/Agentweaver.Projects.Config/Agentweaver.Projects.Config.csproj --runtime linux-x64 --locked-mode -p:AgentweaverUseLinuxX64LockFile=true && \
    dotnet publish services/projects-config/Agentweaver.Projects.Config/Agentweaver.Projects.Config.csproj \
    --configuration Release --runtime linux-x64 --no-restore --no-self-contained -p:UseAppHost=false --output /publish
RUN dotnet restore tests/Agentweaver.Acs.ImageProbe/Agentweaver.Acs.ImageProbe.csproj --runtime linux-x64 --locked-mode -p:AgentweaverUseLinuxX64LockFile=true && \
    dotnet publish tests/Agentweaver.Acs.ImageProbe/Agentweaver.Acs.ImageProbe.csproj \
    --configuration Release --runtime linux-x64 --no-restore --no-self-contained -p:UseAppHost=false --output /acs-probe && \
    test -s /acs-probe/libagent_control_specification.so && \
    rm /acs-probe/libagent_control_specification.so && \
    echo '416b7a116742e81846655db09ed7854dc5441dd05361db13828088a2e11f8bf7  eng/acs/nuget/AgentControlSpecification.0.4.0-beta.0.nupkg' | sha256sum --check --status && \
    echo '286fe960ca9d25f01839dfc3877c9ae8a088334b23f15cc8632384ad04bd037c  /publish/libagent_control_specification.so' | sha256sum --check --status
RUN test -s eng/acs/opa_linux_amd64_static && \
    echo '00d114b94fdb1606a48cccdfc73c9ccdc62c38721150131ae578d5ff3df5c084  eng/acs/opa_linux_amd64_static' | sha256sum --check --status && \
    cp eng/acs/opa_linux_amd64_static /publish/opa && \
    chmod 0755 /publish/opa

FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/aspnet:10.0@sha256:222759b391a1aaf241166672c8f99b2d4ada452e7b5319f3c6e8f265a37b5ad4
WORKDIR /app
COPY --from=build --chown=1654:1654 /publish/ ./
RUN mkdir /app/.acs-probe && chown 1654:1654 /app/.acs-probe
ENV ASPNETCORE_URLS=https://+:8443 \
    ACS_OPA_PATH=/app/opa \
    LD_LIBRARY_PATH=/app
ADD --checksum=sha256:c5b0666b4cb676901f90dfcb37106783c5fe2077b04590973b885950611b30ee --chmod=0555 \
    https://github.com/krallin/tini/releases/download/v0.19.0/tini-static-amd64 /usr/local/bin/tini
USER 1654:1654
EXPOSE 8443
RUN --mount=type=bind,from=build,source=/acs-probe,target=/acs-probe,readonly \
    test -s /app/libagent_control_specification.so && \
    echo '286fe960ca9d25f01839dfc3877c9ae8a088334b23f15cc8632384ad04bd037c  /app/libagent_control_specification.so' | sha256sum --check --status && \
    test -x /app/opa && \
    echo '00d114b94fdb1606a48cccdfc73c9ccdc62c38721150131ae578d5ff3df5c084  /app/opa' | sha256sum --check --status && \
    ACS_PROBE_TEMP_DIRECTORY=/app/.acs-probe TMPDIR=/app/.acs-probe \
    TEMP=/app/.acs-probe TMP=/app/.acs-probe \
    dotnet /acs-probe/Agentweaver.Acs.ImageProbe.dll
ENTRYPOINT ["/usr/local/bin/tini", "--", "dotnet", "/app/Agentweaver.Projects.Config.dll"]
