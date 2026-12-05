-keep class pjfc.worker.WorkerLauncher {
    public static java.lang.String tryStart(android.content.Context, java.lang.String, java.lang.String, boolean);
}

-keep class pjfc.worker.WorkerLauncher$LaunchService {
    public <init>(android.content.Context);
    protected boolean onTransact(int, android.os.Parcel, android.os.Parcel, int);
}
