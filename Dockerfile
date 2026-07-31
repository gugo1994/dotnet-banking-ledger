# syntax=docker/dockerfile:1
# ---------------------------------------------------------------------------
# One parameterised multi-stage Dockerfile builds every .NET service.
# Build context is the repository root because Central Package Management needs
# Directory.Packages.props / Directory.Build.props to be visible to the restore.
#
#   docker build --build-arg SERVICE_DIR=AccountLedgerService \
#                --build-arg SERVICE_NAME=AccountLedgerService.Api .
# ---------------------------------------------------------------------------
ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG SERVICE_DIR
ARG SERVICE_NAME
WORKDIR /src

# Copy the build/version policy first: these files change rarely, so the restore
# layer below stays cached across normal source edits.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/

RUN dotnet restore "src/${SERVICE_DIR}/${SERVICE_NAME}/${SERVICE_NAME}.csproj"
RUN dotnet publish "src/${SERVICE_DIR}/${SERVICE_NAME}/${SERVICE_NAME}.csproj" \
      -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
ARG SERVICE_NAME
WORKDIR /app

# Run as a non-root user. The aspnet image ships an "app" user (uid 1654).
USER app
COPY --from=build --chown=app:app /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1 \
    ASPNETCORE_ENVIRONMENT=Docker
EXPOSE 8080

# SERVICE_NAME is a build-arg, not available at runtime, so bake it into the entrypoint.
ENV SERVICE_DLL=${SERVICE_NAME}.dll
ENTRYPOINT ["sh", "-c", "exec dotnet $SERVICE_DLL"]
