package dev.distributish.sample

import android.app.Activity
import android.os.Bundle
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import android.widget.Toast
import dev.distributish.updater.DistributishUpdater
import dev.distributish.updater.UpdateConfig
import dev.distributish.updater.UpdateCheckResult
import dev.distributish.updater.UpdateTrigger

class MainActivity : Activity() {
    private lateinit var updater: DistributishUpdater

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        val preferences = getSharedPreferences("sample", MODE_PRIVATE)
        val note = findViewById<EditText>(R.id.note)
        note.setText(preferences.getString("note", ""))
        findViewById<TextView>(R.id.build).text = "当前构建 ${BuildConfig.VERSION_CODE}"
        findViewById<Button>(R.id.save).setOnClickListener {
            preferences.edit().putString("note", note.text.toString()).apply()
            Toast.makeText(this, "已保存", Toast.LENGTH_SHORT).show()
        }
        updater = DistributishUpdater(this, UpdateConfig(
            baseUrl = BuildConfig.UPDATE_URL,
            appId = BuildConfig.UPDATE_APP,
            publicKeyPem = BuildConfig.UPDATE_KEY,
        ))
        findViewById<Button>(R.id.check).setOnClickListener {
            updater.checkAndPrompt(this, UpdateTrigger.MANUAL)
        }
        findViewById<Button>(R.id.check_parameters).setOnClickListener {
            updater.checkWithParameters { response ->
                val status = when (val result = response.result) {
                    is UpdateCheckResult.Available -> "update build ${result.offer.build}"
                    UpdateCheckResult.NoUpdate -> "no update"
                    is UpdateCheckResult.Failed -> "failed: ${result.error.message}"
                }
                Toast.makeText(this, "$status\n${response.parameters}", Toast.LENGTH_LONG).show()
            }
        }
        if (savedInstanceState == null) updater.checkAndPrompt(this, UpdateTrigger.AUTOMATIC)
    }
}
