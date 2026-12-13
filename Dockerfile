# One build stage, two runtime targets: `web` (Blazor UI) and `worker` (scheduler + CLI).
# The compiled CSS (src/Kfg.Web/wwwroot/css/app.css) is committed, so no Node step is needed.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props BudapestTransitDelays.slnx ./
COPY src/Kfg.Core/Kfg.Core.csproj src/Kfg.Core/
COPY src/Kfg.Web/Kfg.Web.csproj src/Kfg.Web/
COPY src/Kfg.Worker/Kfg.Worker.csproj src/Kfg.Worker/
RUN dotnet restore src/Kfg.Web/Kfg.Web.csproj && dotnet restore src/Kfg.Worker/Kfg.Worker.csproj
COPY src/ src/
RUN dotnet publish src/Kfg.Web/Kfg.Web.csproj -c Release --no-restore -o /out/web \
 && dotnet publish src/Kfg.Worker/Kfg.Worker.csproj -c Release --no-restore -o /out/worker

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS web
WORKDIR /app
COPY --from=build /out/web .
ENV ASPNETCORE_HTTP_PORTS=8080 TZ=Europe/Budapest
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Kfg.Web.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS worker
WORKDIR /app
COPY --from=build /out/worker .
ENV TZ=Europe/Budapest
USER $APP_UID
ENTRYPOINT ["dotnet", "Kfg.Worker.dll"]
