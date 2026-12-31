FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY Directory.Build.props ./
COPY src/Kitchen.Api/Kitchen.Api.csproj src/Kitchen.Api/
RUN dotnet restore src/Kitchen.Api
COPY src/Kitchen.Api src/Kitchen.Api
RUN dotnet publish src/Kitchen.Api -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Kitchen.Api.dll"]
