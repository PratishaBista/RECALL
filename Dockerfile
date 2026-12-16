FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# Restored separately so that code changes reuse the cached packages.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Recall.Core/*.csproj src/Recall.Core/
COPY src/Recall.Web/*.csproj src/Recall.Web/
COPY src/Recall.Worker/*.csproj src/Recall.Worker/
RUN dotnet restore src/Recall.Web && dotnet restore src/Recall.Worker

COPY src/ src/
RUN dotnet publish src/Recall.Web -c Release --no-restore -o /out/web \
 && dotnet publish src/Recall.Worker -c Release --no-restore -o /out/worker

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
# A volume mounted here inherits this ownership, which lets the non-root user write keys.
RUN mkdir /keys && chown $APP_UID /keys && chmod 700 /keys
ENV App__KeyRingPath=/keys
USER $APP_UID

FROM base AS worker
COPY --from=build /out/worker .
ENTRYPOINT ["dotnet", "Recall.Worker.dll"]

FROM base AS web
COPY --from=build /out/web .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Recall.Web.dll"]
