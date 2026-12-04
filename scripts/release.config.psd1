# What scripts/Release.ps1 needs to know about Reporting-Service. The script is the same in SM-Portal; only this file
# differs. Procedure: docs/runbooks/release-versioning.md.
@{
    Name           = 'Reporting-Service'
    Runbook        = 'docs/runbooks/uat-deployment.md'

    # No page of its own.
    Frontend       = ''

    # The service that publish builds, and the file whose stamp it checks.
    PublishProject = 'src/Reporting.Api/Reporting.Api.csproj'
    Assembly       = 'Reporting.Api.dll'

    # Changes under these need a changelog line (Markdown and tests excepted), and untracked files here stop a build.
    CodePaths      = @('src/', 'Directory.Build.props')

    # prepare runs these before the release commit.
    Tests          = @(
        @{ Path = '.'; Command = 'dotnet'; Arguments = @('test') }
    )

    # Reporting-Service needs no particular SM-Portal release.
    Requires       = ''

    # Where confirm tells you to read the deployed version.
    DeployedHint   = '"version" in GET /api/v1/health, or "reporting" in SM-Portal''s GET /api/version'
    RequiresHint   = ''
}
