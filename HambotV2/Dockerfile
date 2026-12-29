# See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

# This stage is used when running from VS in fast mode (Default for Debug configuration).
# The ASP.NET Core runtime image (not the plain runtime): the bot hosts the MCP endpoint
# with Kestrel in-process (design §3.11), which requires the ASP.NET Core shared framework.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app


# This stage is used to build the service project
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
# The raw version pieces (design §3.9): the Docker build context excludes .git, so the
# release tag and commit hash cannot be read here — build with:
#   --build-arg BOT_VERSION_TAG=v1.2.3 --build-arg BOT_VERSION_COMMIT=1639324
# (deploy.sh exports both; without them the bot falls back to 0.0.0+unknown).
ARG BOT_VERSION_TAG
ARG BOT_VERSION_COMMIT
WORKDIR /src
COPY ["HambotV2/HambotV2.csproj", "HambotV2/"]
RUN dotnet restore "./HambotV2/HambotV2.csproj"
COPY . .
WORKDIR "/src/HambotV2"
RUN dotnet build "./HambotV2.csproj" -c $BUILD_CONFIGURATION -o /app/build -p:BotVersionTag="$BOT_VERSION_TAG" -p:BotVersionCommit="$BOT_VERSION_COMMIT"

# This stage is used to publish the service project to be copied to the final stage
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
ARG BOT_VERSION_TAG
ARG BOT_VERSION_COMMIT
RUN dotnet publish "./HambotV2.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false -p:BotVersionTag="$BOT_VERSION_TAG" -p:BotVersionCommit="$BOT_VERSION_COMMIT"

# This stage is used in production or when running from VS in regular mode (Default when not using the Debug configuration)
FROM base AS final
USER root
# The upgrade first is deliberate (security scan, design §5.3): the noble base image ships
# vulnerable apt/libpcre2/glibc/gnutls until patched — upgrading swaps in the fixed apt
# (CVE-2026-109518) before anything else is downloaded in this stage, and pulls the
# security pocket for the rest (e.g. libpcre2-8-0 10.42-4ubuntu2.2).
RUN apt-get update \
    && apt-get upgrade -y \
    && apt-get install -y --no-install-recommends ca-certificates \
    && rm -rf /var/lib/apt/lists/*
# ca-certificates stays: .NET resolves Discord/LLM/MCP TLS through the system CA bundle.
# The bot runs no pg tools. On-demand work goes to the sidecar over request files
# (design §5.2). The bot joins the sidecar's group (gid 2000) for volume access.
# The noble base image already ships a `backup` group (gid 34), so the shared
# group gets a distinct name here; volume access goes by gid, not by name.
RUN groupadd -g 2000 backupshare \
    && usermod -aG backupshare app
# USER by name, not $APP_UID, so the runtime applies the supplementary group.
USER app
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "HambotV2.dll"]