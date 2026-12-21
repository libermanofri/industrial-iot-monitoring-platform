# syntax=docker/dockerfile:1
# ---- build: restore (cached layer) then publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/IndustrialMonitoring.Api/IndustrialMonitoring.Api.csproj src/IndustrialMonitoring.Api/
COPY tests/IndustrialMonitoring.Api.Tests/IndustrialMonitoring.Api.Tests.csproj tests/IndustrialMonitoring.Api.Tests/
RUN dotnet restore src/IndustrialMonitoring.Api/IndustrialMonitoring.Api.csproj
COPY src/ src/
RUN dotnet publish src/IndustrialMonitoring.Api/IndustrialMonitoring.Api.csproj -c Release -o /app --no-restore

# ---- test: `docker build --target test backend/`
FROM build AS test
RUN dotnet restore tests/IndustrialMonitoring.Api.Tests/IndustrialMonitoring.Api.Tests.csproj
COPY tests/ tests/
RUN dotnet test tests/IndustrialMonitoring.Api.Tests/IndustrialMonitoring.Api.Tests.csproj -c Release --no-restore \
    --logger "console;verbosity=normal"

# ---- runtime: ASP.NET Core runtime only, non-root
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
USER app
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_gcServer=0
EXPOSE 8080
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "IndustrialMonitoring.Api.dll"]
