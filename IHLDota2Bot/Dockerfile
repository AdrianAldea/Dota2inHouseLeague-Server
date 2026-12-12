# See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

# This stage is used when running from VS in fast mode (Default for Debug configuration)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
# Steam refresh tokens are stored here (mount a volume on it) so the bots don't redo
# the password login, and trip Steam's login throttle, on every restart. Created up
# front so the volume belongs to the non-root app user.
RUN mkdir -p /home/app/.local/share/IHLDota2Bot && chown -R app:app /home/app/.local
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081


# This stage is used to build the service project
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Directory.Build.props", "./"]
COPY ["IHLDota2Bot/IHLDota2Bot.csproj", "IHLDota2Bot/"]
COPY ["IHLDota2Bot.Common/IHLDota2Bot.Common.csproj", "IHLDota2Bot.Common/"]
COPY ["IHLDota2Bot.ServiceDefaults/IHLDota2Bot.ServiceDefaults.csproj", "IHLDota2Bot.ServiceDefaults/"]
RUN dotnet restore "./IHLDota2Bot/IHLDota2Bot.csproj"
COPY . .
WORKDIR "/src/IHLDota2Bot"
RUN dotnet build "./IHLDota2Bot.csproj" -c $BUILD_CONFIGURATION -o /app/build

# This stage is used to publish the service project to be copied to the final stage
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./IHLDota2Bot.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

# This stage is used in production or when running from VS in regular mode (Default when not using the Debug configuration)
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "IHLDota2Bot.dll"]
