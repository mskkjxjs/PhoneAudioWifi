package local.phoneaudio.wifi;
import android.content.*;
import android.database.Cursor;
import android.net.Uri;
import android.os.*;
import android.util.Base64;
import java.security.SecureRandom;

// Optional first-time local provisioning from an authorized Android shell.
// No network API can read the pairing key. Streaming works without this provider.
public final class LocalSetup extends ContentProvider {
    static SharedPreferences prefs(Context c) {return c.getSharedPreferences("link",Context.MODE_PRIVATE);}
    static synchronized byte[] key(Context c) {
        SharedPreferences p=prefs(c);
        String s=p.getString("secret",null);
        if (s!=null) return Base64.decode(s,Base64.NO_WRAP);
        byte[] secret=new byte[32];
        new SecureRandom().nextBytes(secret);
        if(!p.edit().putString("secret",Base64.encodeToString(secret,Base64.NO_WRAP)).commit())
            throw new IllegalStateException("Pairing storage unavailable");
        return secret;
    }
    public boolean onCreate(){return true;}
    public Bundle call(String method,String arg,Bundle extras) {
        if (Binder.getCallingUid()!=2000) throw new SecurityException("Requires authorized shell");
        Context ctx=getContext();
        Bundle result=new Bundle();
        switch(method) {
            case "pair": result.putString("key",Base64.encodeToString(key(ctx),Base64.NO_WRAP));break;
            case "mode":
                int m=Integer.parseInt(arg);
                if(m<0 || m>2) throw new IllegalArgumentException();
                PlayerService.setMode(ctx,m);
                break;
            case "status":break;
            default:throw new IllegalArgumentException();
        }
        result.putString("report",PlayerService.debug());
        return result;
    }
    public Cursor query(Uri u,String[] a,String s,String[] b,String o){return null;}
    public String getType(Uri u){return null;}
    public Uri insert(Uri u,ContentValues v){return null;}
    public int delete(Uri u,String w,String[] a){return 0;}
    public int update(Uri u,ContentValues v,String w,String[] a){return 0;}
}