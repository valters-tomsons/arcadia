namespace Arcadia.EA.Ports;

public enum FeslGamePort : int
{
    BadCompanyPS3 = 18800,
    RomePS3 = 18121,
    RomeDemoPS3 = 18171,
    BeachPS3 = 18231,
    RomePC = 18390,
    ArmyOfTwoPS3 = 18340,
    ArmyOfTwo2PS3 = 18141,
    NfsShift = 18221,
    NfsCarbon = 18230,
    NfsUndercover = 18930,
    NfsProStreet = 18600,
    TeamFortress2 = 18450,
    LotrConquest = 18870,
    Mercenaries2 = 18720,
    SimpsonsGame = 18550,
    Godfather2 = 18990,
    MoHAirborne = 18260,
    CNCRA3 = 18290,
    Skate = 18420,
    Skate2 = 18040,
}

public enum TheaterGamePort : int
{
    BadCompanyPS3 = 18805,
    RomePS3 = 18126,
    BeachPS3 = 18236,
    RomePC = 18395,
    TeamFortress2 = 18455
}

public enum MessengerGamePort : int
{
    TeamFortress2 = 13505
}

public enum FeslServerPort : int
{
    RomePC = 19021,
    MohAirbornePC = 18240
}

public enum TheaterServerPort : int
{
    RomePC = 19026
}

public static class PortExtensions
{
    public static bool IsFeslPort(int port) => Enum.IsDefined(typeof(FeslGamePort), port) || Enum.IsDefined(typeof(FeslServerPort), port);
    public static bool IsTheater(int port) => Enum.IsDefined(typeof(TheaterGamePort), port) || Enum.IsDefined(typeof(TheaterServerPort), port);
    public static bool IsMessenger(int port) => Enum.IsDefined(typeof(MessengerGamePort), port);
}