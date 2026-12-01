FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ItsmNc.Api/ItsmNc.Api.csproj ItsmNc.Api/
RUN dotnet restore ItsmNc.Api/ItsmNc.Api.csproj
COPY ItsmNc.Api/ ItsmNc.Api/
RUN dotnet publish ItsmNc.Api/ItsmNc.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=10000
EXPOSE 10000
COPY --from=build /app/publish/ ./
USER $APP_UID
ENTRYPOINT ["dotnet", "ItsmNc.Api.dll"]
