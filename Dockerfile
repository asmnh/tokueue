FROM --platform=$BUILDPLATFORM node:24-alpine AS status-ui
WORKDIR /status-ui
COPY src/Tokueue.Status.Web/package.json src/Tokueue.Status.Web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/Tokueue.Status.Web/ ./
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props LICENSE THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
COPY --from=status-ui /status-ui/dist/ src/Tokueue.Api/wwwroot/status/
ARG TARGETARCH
RUN dotnet publish src/Tokueue.Api -a "$TARGETARCH" --self-contained false -c Release -o /app/publish -p:UseAppHost=false -p:BuildStatusUi=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Tokueue.Api.dll"]
